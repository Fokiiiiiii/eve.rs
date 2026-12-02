using Eve.Services.Space.Gates;

namespace Eve.Host.PublicGateway;

internal static class StargateLockGateway
{
    private const string Prefix = "eve_public.stargate.lock.api.";

    public static IReadOnlyDictionary<string, GatewayHandler> Handlers(Func<long, EmanationLocks.Lock?> activeLock) =>
        new Dictionary<string, GatewayHandler>(StringComparer.Ordinal)
        {
            [Prefix + "GetRestrictedSystemsRequest"] = (request, _) =>
            {
                const string response = Prefix + "GetRestrictedSystemsResponse";
                if (request.CharacterId is null)
                    return Task.FromResult(new GatewayAnswer(400, "no active character", response, []));
                var payload = new ProtoWriter();
                foreach (var system in EmanationLocks.RestrictedSystems)
                    payload.Message(1, Identifier(system));
                return Task.FromResult(new GatewayAnswer(200, "", response, payload.ToArray()));
            },
            [Prefix + "GetRequest"] = (request, _) =>
            {
                const string response = Prefix + "GetResponse";
                if (request.CharacterId is not { } character)
                    return Task.FromResult(new GatewayAnswer(400, "no active character", response, []));
                if (activeLock(character) is not { } active)
                    return Task.FromResult(new GatewayAnswer(404, "no active gate lock", response, []));
                var payload = new ProtoWriter();
                payload.Message(1, Identifier(active.GateId));
                payload.Message(2, Expiry(active));
                return Task.FromResult(new GatewayAnswer(200, "", response, payload.ToArray()));
            },
        };

    public static void Publish(NoticeHub notices, long character, EmanationLocks.Lock gateLock, bool activated)
    {
        var payload = new ProtoWriter();
        payload.Message(1, Identifier(gateLock.SolarSystemId));
        payload.Message(2, Identifier(gateLock.GateId));
        if (activated)
            payload.Message(3, Expiry(gateLock));
        notices.Publish(Prefix + (activated ? "ActivatedNotice" : "DeactivatedNotice"), payload.ToArray(), character: character);
    }

    private static byte[] Identifier(long id)
    {
        var payload = new ProtoWriter();
        payload.Uint(1, (ulong)id);
        return payload.ToArray();
    }

    private static byte[] Expiry(EmanationLocks.Lock gateLock)
    {
        var payload = new ProtoWriter();
        payload.Uint(1, (ulong)(gateLock.ExpiresMs / 1_000));
        payload.Uint(2, (ulong)(gateLock.ExpiresMs % 1_000 * 1_000_000));
        return payload.ToArray();
    }
}
