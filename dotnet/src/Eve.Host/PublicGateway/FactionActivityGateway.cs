using Eve.FactionWarfare;

namespace Eve.Host.PublicGateway;

internal static class FactionActivityGateway
{
    public const string RequestType = "eve_public.faction.activity.GetSolarSystemScoresRequest";
    private const string ResponseType = "eve_public.faction.activity.GetSolarSystemScoresResponse";

    public static GatewayHandler ReadScores(
        Func<long, CancellationToken, Task<(FwSystem? System, IReadOnlyDictionary<long, int>? Floors)>> readSystem) => async (request, cancellationToken) =>
    {
        if (request.CharacterId is null)
            return new GatewayAnswer(400, "no active character", ResponseType, []);
        var system = SkillPlanWire.Message(request.Payload, 1) ?? ReadOnlyMemory<byte>.Empty;
        var systemId = SkillPlanWire.VarintOf(system, 1);
        if (systemId <= 0)
            return new GatewayAnswer(400, "no solar system", ResponseType, []);

        var payload = new ProtoWriter();
        payload.Message(1, Identifier(systemId));
        var (occupation, floors) = await readSystem(systemId, cancellationToken);
        if (occupation is not null && FwFactions.OccupationEnemyOf(occupation.OccupierId) is > 0 and var enemy)
        {
            payload.Message(2, Score(occupation.OccupierId, floors));
            payload.Message(2, Score(enemy, floors));
        }
        return new GatewayAnswer(200, "", ResponseType, payload.ToArray());
    };

    private static byte[] Score(long factionId, IReadOnlyDictionary<long, int>? floors)
    {
        var score = new ProtoWriter();
        score.Message(1, Identifier(factionId));
        if (floors?.GetValueOrDefault(factionId) is > 0 and var floor)
            score.Uint(3, (ulong)floor);
        return score.ToArray();
    }

    private static byte[] Identifier(long id)
    {
        var identifier = new ProtoWriter();
        identifier.Uint(1, checked((ulong)id));
        return identifier.ToArray();
    }
}
