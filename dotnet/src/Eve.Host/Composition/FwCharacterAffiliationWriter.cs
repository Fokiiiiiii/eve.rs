using Eve.Characters;
using Eve.FactionWarfare;
using Eve.Relations;
using Npgsql;

namespace Eve.Host;

internal sealed class FwCharacterAffiliationWriter(
    NpgsqlDataSource source,
    PgCharacterStore characters,
    RelationStore relations)
{
    public async Task<bool> SaveAsync(
        long characterId,
        long? factionId,
        long cooldownFileTime,
        CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        // A duplicate retirement must not move the 24-hour deadline or clear another affiliation.
        if (factionId is null && cooldownFileTime > 0 &&
            await characters.LockAndGetAsync(connection, transaction, characterId, cancellationToken) is not { DirectFactionId: > 0 })
            return false;
        if (!await characters.SetFactionWarfareStateAsync(connection, transaction, characterId, factionId, cooldownFileTime, cancellationToken))
            return false;
        await SetAffiliationAsync(connection, transaction, characterId, factionId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async ValueTask<long?> ReadDirectEnlistmentDateAsync(long characterId, long factionId, CancellationToken cancellationToken)
    {
        var relation = await relations.GetAsync(RelationKinds.FactionMember.Name, characterId, factionId, cancellationToken: cancellationToken);
        return relation is null ? null : Eve.Services.Py.FileTimeFromUnixMs(relation.SinceMs);
    }

    internal async Task UpdateMilitiaMembershipAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Character character, long destination, long nowMs, CancellationToken cancellationToken)
    {
        if (destination == character.CorporationId)
            return;
        long oldMilitia = FwFactions.FactionOfMilitiaCorporation(character.CorporationId);
        long newMilitia = FwFactions.FactionOfMilitiaCorporation(destination);
        if (oldMilitia == 0 && newMilitia == 0)
            return;
        long cooldown = newMilitia > 0 ? 0 : DateTimeOffset.FromUnixTimeMilliseconds(nowMs).Add(FwRules.EnlistmentCooldown).ToFileTime();
        if (!await characters.SetFactionWarfareStateAsync(connection, transaction, character.Id, null, cooldown, cancellationToken))
            throw new InvalidOperationException("the militia member's faction state was not saved");
        await SetAffiliationAsync(connection, transaction, character.Id, newMilitia > 0 ? newMilitia : null, cancellationToken);
    }

    public async Task ReconcileAsync(long characterId, long? factionId, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await SetAffiliationAsync(connection, transaction, characterId, factionId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task SetAffiliationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long characterId,
        long? factionId,
        CancellationToken cancellationToken)
    {
        var existing = await relations.FromAsync(RelationKinds.FactionMember.Name, characterId, connection, transaction, cancellationToken);
        if (factionId is > 0)
        {
            if (existing.Count == 1 && existing[0].Object == factionId.Value)
                return;
            await relations.SetAsync(connection, transaction, RelationKinds.FactionMember.Name,
                characterId, factionId.Value, 1, "faction warfare enlistment", cancellationToken: cancellationToken);
            return;
        }

        foreach (var relation in existing)
            await relations.EndAsync(connection, transaction, RelationKinds.FactionMember.Name, characterId, relation.Object,
                "faction warfare enlistment removed", cancellationToken);
    }
}
