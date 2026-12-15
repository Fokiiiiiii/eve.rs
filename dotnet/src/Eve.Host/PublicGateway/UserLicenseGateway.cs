using System.Text;
using Eve.Services.Core;

namespace Eve.Host.PublicGateway;

internal static class UserLicenseGateway
{
    public const string RequestType = "eve_public.user.license.api.GetRequest";
    public const string ResponseType = "eve_public.user.license.api.GetResponse";
    public const string OmegaLicenseType = "eve_clonestate_omega";

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal sealed record Notice(string TypeName, byte[] Payload);

    public static GatewayHandler GetRequest(OmegaLicenses licenses) => (request, _) =>
    {
        if (request.AuthenticatedAccountId is not { } accountId || accountId <= 0)
            return Task.FromResult(new GatewayAnswer(401, "authentication required", ResponseType, []));

        if (!TryReadLicenseType(request.Payload, out var licenseType))
            return Task.FromResult(new GatewayAnswer(400, "invalid license identifier", ResponseType, []));

        if (!string.Equals(licenseType, OmegaLicenseType, StringComparison.Ordinal))
            return Task.FromResult(new GatewayAnswer(404, "license not found", ResponseType, []));

        var license = licenses.ActiveStoredLicense(accountId);
        if (license is null)
            return Task.FromResult(new GatewayAnswer(404, "license not found", ResponseType, []));

        var response = new ProtoWriter();
        response.Message(1, Attributes(DateTimeOffset.FromFileTime(license.ExpiryFileTime), license.LastModifiedAt));
        return Task.FromResult(new GatewayAnswer(200, string.Empty, ResponseType, response.ToArray()));
    };

    public static IReadOnlyList<Notice> ForSubscriptionTransition(
        DateTimeOffset? previousEnd, DateTimeOffset newEnd, DateTimeOffset lastModifiedAt, DateTimeOffset now)
    {
        var notices = new List<Notice>();
        if (previousEnd is null)
        {
            if (newEnd > now)
                notices.Add(BuildNotice("CreatedNotice", newEnd, lastModifiedAt));
            return notices;
        }

        var previous = previousEnd.Value;
        if (previous <= now && newEnd > now)
            notices.Add(BuildNotice("ActivatedNotice", newEnd, lastModifiedAt));
        else if (previous > now && newEnd <= now)
        {
            notices.Add(BuildNotice("ExpiryDateReducedNotice", newEnd, lastModifiedAt));
            notices.Add(BuildNotice("ExpiredNotice", now, lastModifiedAt));
        }
        else if (previous > now && newEnd > now && newEnd > previous)
            notices.Add(BuildNotice("ExpiryDateExtendedNotice", newEnd, lastModifiedAt));
        else if (previous > now && newEnd > now && newEnd < previous)
            notices.Add(BuildNotice("ExpiryDateReducedNotice", newEnd, lastModifiedAt));
        return notices;
    }

    private static Notice BuildNotice(string noticeName, DateTimeOffset expiry, DateTimeOffset lastModifiedAt)
    {
        var payload = new ProtoWriter();
        var identifier = new ProtoWriter();
        identifier.String(1, OmegaLicenseType);
        payload.Message(1, identifier.ToArray());
        payload.Message(2, Attributes(expiry, lastModifiedAt));
        return new Notice($"eve_public.user.license.api.{noticeName}", payload.ToArray());
    }

    private static bool TryReadLicenseType(ReadOnlyMemory<byte> payload, out string licenseType)
    {
        licenseType = string.Empty;
        try
        {
            var identifier = ProtoReader.Fields(payload)
                .LastOrDefault(field => field.Number == 1 && field.WireType == 2);
            if (identifier.Number != 1)
                return false;

            var type = ProtoReader.Fields(identifier.Bytes)
                .LastOrDefault(field => field.Number == 1 && field.WireType == 2);
            if (type.Number != 1)
                return false;

            licenseType = StrictUtf8.GetString(type.Bytes.Span);
            return !string.IsNullOrWhiteSpace(licenseType);
        }
        catch (FormatException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static byte[] Attributes(DateTimeOffset expiry, DateTimeOffset lastModifiedAt)
    {
        var attributes = new ProtoWriter();
        attributes.Message(2, Timestamp(expiry));
        attributes.Message(3, Timestamp(lastModifiedAt));
        return attributes.ToArray();
    }

    private static byte[] Timestamp(DateTimeOffset value)
    {
        var seconds = value.ToUnixTimeSeconds();
        var fractionalTicks = value.UtcTicks - DateTimeOffset.UnixEpoch.UtcTicks - seconds * TimeSpan.TicksPerSecond;
        var timestamp = new ProtoWriter();
        timestamp.Uint(1, unchecked((ulong)seconds));
        timestamp.Uint(2, checked((ulong)(fractionalTicks * 100)));
        return timestamp.ToArray();
    }
}
