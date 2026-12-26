using System.Text.Json.Nodes;
using Eve.Data;
using Eve.Events;
using Eve.Services.Space;
using Eve.Services.Space.Incursions;
using Eve.Universe;
using Npgsql;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private readonly ClientGroupRewards groupRewards = ClientGroupRewards.Load(Environment.GetEnvironmentVariable(ClientStaticData.DirectoryVariable));

    /// <summary>The payout of the incursion sites on the wallets, the loyalty points, the fleets and the corporations of the host.</summary>
    private IncursionRewards IncursionPayout(string spaceSchema) =>
        new(source, spaceSchema, economyWallets, loyaltyPoints)
        {
            GroupRewards = groupRewards,
            FleetsOf = (connection, transaction, characterIds, token) => fleetStore.FleetIdsAsync(connection, transaction, characterIds, token),
            TaxTermsOf = async (characterId, token) =>
            {
                var member = await corporations.MemberAsync(characterId, token);
                var corporation = member is null ? null : await corporations.GetAsync(member.CorporationId, token);
                return corporation is null
                    ? new IncursionTaxTerms(0, false, 0, 0)
                    : new IncursionTaxTerms(corporation.Id, corporation.IsNpc, corporation.TaxRate, corporation.IsNpc ? 0 : corporation.LoyaltyPointTaxRate);
            },
            NotifyFreedAsync = NotifyConstellationFreedAsync,
        };

    /// <summary>"Liberation of ... complete" from CONCORD (<c>notificationTypeIncursionCompletedMsg</c>, <c>ParamIncursionCompletedNotification</c>), with the first ten pilots.</summary>
    private async Task NotifyConstellationFreedAsync(EventContext context, long incursionId, int solarSystemId, IReadOnlyList<long> pilots, IReadOnlyList<IncursionHonour> honours,
        CancellationToken cancellationToken)
    {
        const int incursionCompleted = 91, miscellaneous = 4;
        if (notificationMailbox is { } mailbox)
            await mailbox.WriteNotificationsAsync(Eve.Wallet.LoyaltyPointStore.ConcordIssuerId, incursionCompleted, miscellaneous, pilots, $"incursion-freed:{incursionId}",
                new JsonObject
                {
                    ["solarSystemID"] = solarSystemId,
                    ["topTen"] = new JsonArray([.. honours.Select(honour => (JsonNode)new JsonArray(honour.CharacterId, honour.LoyaltyPoints))]),
                }, cancellationToken, context);
    }

    /// <summary>The top of each system's collidable celestial bodies on the Y axis, using the simulation's SDE coordinates.</summary>
    private static async Task<IReadOnlyDictionary<int, double>> ReadIncursionCelestialEdgesAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, IReadOnlyList<int> systems, CancellationToken cancellationToken)
    {
        const string sql = """
            WITH stars AS (
                SELECT doc FROM sde."mapStars" WHERE (doc->>'solarSystemID')::integer = ANY($1)
            ), bodies AS (
                SELECT doc FROM stars
                UNION ALL
                SELECT doc FROM sde."mapPlanets" WHERE (doc->>'solarSystemID')::integer = ANY($1)
                UNION ALL
                SELECT doc FROM sde."mapMoons" WHERE (doc->>'solarSystemID')::integer = ANY($1)
            )
            SELECT (b.doc->>'solarSystemID')::integer,
                MAX(COALESCE((b.doc->'position'->>'y')::double precision, 0)
                    + COALESCE((b.doc->>'radius')::double precision, (t.doc->>'radius')::double precision, 0))
            FROM bodies b
            LEFT JOIN sde.types t ON t.key = b.doc->>'typeID'
            GROUP BY 1
            HAVING (b.doc->>'solarSystemID')::integer IN (SELECT (doc->>'solarSystemID')::integer FROM stars)
            """;
        var edges = new Dictionary<int, double>(systems.Count);
        await using var command = Sql.Command(connection, transaction, sql, systems.ToArray());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            edges.Add(reader.GetInt32(0), reader.GetDouble(1));
        return edges;
    }
}
