using Eve.FactionWarfare;

namespace Eve.Host.PublicGateway;

internal static class FactionActivityGateway
{
    public const string RequestType = "eve_public.faction.activity.GetSolarSystemScoresRequest";
    private const string ResponseType = "eve_public.faction.activity.GetSolarSystemScoresResponse";

    public static GatewayHandler ReadScores(Func<long, CancellationToken, Task<FwSystem?>> readSystem) => async (request, cancellationToken) =>
    {
        if (request.CharacterId is null)
            return new GatewayAnswer(400, "no active character", ResponseType, []);
        var system = SkillPlanWire.Message(request.Payload, 1) ?? ReadOnlyMemory<byte>.Empty;
        var systemId = SkillPlanWire.VarintOf(system, 1);
        if (systemId <= 0)
            return new GatewayAnswer(400, "no solar system", ResponseType, []);

        var payload = new ProtoWriter();
        payload.Message(1, Identifier(systemId));
        if (await readSystem(systemId, cancellationToken) is { } occupation
            && FwFactions.OccupationEnemyOf(occupation.OccupierId) is > 0 and var enemy)
        {
            // The occupation store has victory points and LP, but no advantage contribution or terrain floor.
            // Both scores use their protobuf default of zero.
            payload.Message(2, ZeroScore(occupation.OccupierId));
            payload.Message(2, ZeroScore(enemy));
        }
        return new GatewayAnswer(200, "", ResponseType, payload.ToArray());
    };

    private static byte[] ZeroScore(long factionId)
    {
        var score = new ProtoWriter();
        score.Message(1, Identifier(factionId));
        return score.ToArray();
    }

    private static byte[] Identifier(long id)
    {
        var identifier = new ProtoWriter();
        identifier.Uint(1, checked((ulong)id));
        return identifier.ToArray();
    }
}
