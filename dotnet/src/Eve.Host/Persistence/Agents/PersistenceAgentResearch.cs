using System.Text.Json;
using Eve.Agents;
using Eve.Inventory;
using Eve.Services.Core;
using Eve.Services;
using Eve.Sde;
using Eve.Wallet;
using Npgsql;

namespace Eve.Host;

/// <summary>
/// The R&amp;D agents' server side: the fields from the pinned SDE, and the datacore purchase. The purchase takes the research lock,
/// debits the RP from the project (its points as they stand now), debits the ISK (journal reference type 112, the client's
/// refDatacoreFee), creates the datacores in the station hangar, and re-anchors the project, all in one transaction. A refusal
/// writes nothing. The buyer is told of the datacores after the commit.
/// </summary>
public sealed class PersistenceAgentResearch(
    NpgsqlDataSource source,
    ResearchProjectStore projects,
    WalletTransactions wallets,
    PgItemStore items,
    ItemTypeCatalog types,
    CharacterSessions sessions,
    IReadOnlyDictionary<long, IReadOnlyList<AgentResearchField>> fieldsByAgent,
    Func<long> nowMs,
    Func<ResearchProject, CancellationToken, ValueTask<double>>? rateOf = null) : IAgentResearchPort
{
    /// <summary>The journal reference type of the datacore fee (eve-logic appConst.py:741, refDatacoreFee).</summary>
    public const int DatacoreFeeRefType = 112;

    private const int RequiredSkillAttribute = 182;

    public IReadOnlyList<AgentResearchField> FieldsFor(long agentId) =>
        fieldsByAgent.TryGetValue(agentId, out var fields) ? fields : [];

    public ResearchProjectStore Projects { get; } = projects;

    public async ValueTask<ResearchProject?> RefreshAsync(long characterId, long agentId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await Projects.LockAsync(connection, transaction, characterId, cancellationToken);
        var project = await Projects.ReadAsync(connection, transaction, characterId, agentId, cancellationToken);
        if (project is not null)
            project = await RefreshAsync(connection, transaction, project, now, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return project;
    }

    private async ValueTask<ResearchProject> RefreshAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        ResearchProject project, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (rateOf is null || now < project.StartedAt) return project;
        var rate = await rateOf(project, cancellationToken);
        if (!double.IsFinite(rate) || rate < 0) throw new InvalidOperationException("Invalid research rate.");
        if (rate == project.PointsPerDay) return project;
        var updated = project with
        {
            StartedAt = now,
            RemainderPoints = ResearchProjectStore.AccruedPoints(project, now),
            PointsPerDay = rate,
        };
        await Projects.RebaseAsync(connection, transaction, updated, cancellationToken);
        return updated;
    }

    /// <summary>

    /// (published) and their required skill (dogma attribute 182). The reference builds the same table from these three files.
    /// </summary>
    public static async Task<IReadOnlyDictionary<long, IReadOnlyList<AgentResearchField>>> LoadFieldsAsync(SdeReader sde, CancellationToken cancellationToken)
    {
        var typeRows = await sde.ReadTypeSummariesAsync(cancellationToken);
        var datacores = typeRows
            .Where(row => row.GroupId == AgentResearchFields.DatacoreGroupId && row.Published)
            .Select(row => (long)row.TypeId)
            .ToArray();
        var skillOf = (await sde.ReadAsync("typeDogma", datacores, cancellationToken))
            .ToDictionary(row => row.Key, row => RequiredSkill(row.Doc));
        var types = typeRows.Select(row => new AgentResearchTypeRow(
            row.TypeId,
            row.Name,
            row.GroupId,
            row.Published,
            skillOf.GetValueOrDefault(row.TypeId)));
        var agents = (await sde.ReadAsync("npcCharacters", cancellationToken: cancellationToken)).Select(row => new AgentResearchAgentRow(
            row.Key, AgentTypeId(row.Doc), Skills(row.Doc)));
        return AgentResearchFields.FieldsByAgent(types, agents);
    }

    public async ValueTask<AgentDatacorePurchase> BuyDatacoresAsync(
        long characterId, long agentId, long skillTypeId, long quantity, long stationId, CancellationToken cancellationToken)
    {
        var field = FieldsFor(agentId).FirstOrDefault(candidate => candidate.SkillTypeId == skillTypeId);
        if (field is null || field.DatacoreTypeId <= 0 || quantity <= 0 || stationId <= 0)
            return new AgentDatacorePurchase(AgentDatacoreRefusal.NotDeliverable, 0);
        // The quantity comes from the client: a product that wraps would turn the debit into a credit.
        if (quantity > long.MaxValue / Math.Max(ResearchRules.DatacoreResearchPoints, ResearchRules.DatacoreIsk))
            return new AgentDatacorePurchase(AgentDatacoreRefusal.NotEnoughRp, 0);
        var rpCost = quantity * ResearchRules.DatacoreResearchPoints;
        var iskCost = quantity * ResearchRules.DatacoreIsk;
        var now = nowMs();

        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await Projects.LockAsync(connection, transaction, characterId, cancellationToken);
        var project = await Projects.ReadAsync(connection, transaction, characterId, agentId, cancellationToken);
        if (project is null) return new AgentDatacorePurchase(AgentDatacoreRefusal.NotDeliverable, 0);
        project = await RefreshAsync(connection, transaction, project, DateTimeOffset.FromUnixTimeMilliseconds(now), cancellationToken);
        var accrued = ResearchProjectStore.AccruedPoints(project, DateTimeOffset.FromUnixTimeMilliseconds(now));
        if (accrued < rpCost) return new AgentDatacorePurchase(AgentDatacoreRefusal.NotEnoughRp, 0);

        // Every purchase is its own operation: a key made of the millisecond alone would replay the first debit for a second purchase made in the same millisecond.
        var reference = $"research-datacore:{characterId}:{agentId}:{now}:{Guid.NewGuid():N}";
        WalletSettlement settlement;
        try
        {
            settlement = await wallets.AdjustAsync(connection, transaction, new WalletAccount(characterId), -iskCost, 0,
                DatacoreFeeRefType, "Datacore purchase", now, reference, reference, cancellationToken);
        }
        catch (Exception exception) when (exception is InsufficientFundsException or WalletNotFoundException)
        {
            return new AgentDatacorePurchase(AgentDatacoreRefusal.NotEnoughIsk, 0);
        }

        var itemId = await items.CreateAsync(connection, transaction,
            new NewItem((int)field.DatacoreTypeId, characterId, stationId, ItemFlags.Hangar, quantity), cancellationToken);
        await Projects.RebaseAsync(connection, transaction,
            project with { StartedAt = DateTimeOffset.FromUnixTimeMilliseconds(now), RemainderPoints = accrued - rpCost }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var type = await types.GetAsync((int)field.DatacoreTypeId, cancellationToken);
        sessions.Of(characterId)?.SendNotification("OnItemChange", "clientID",
            InventoryWire.PackedRow(new ItemRow(itemId, (int)field.DatacoreTypeId, characterId, stationId, ItemFlags.Hangar, quantity,
                type?.GroupId ?? 0, type?.CategoryId ?? 0)),
            new Eve.Marshal.PyDict([]), Eve.Marshal.PyNone.Instance);
        // OnDatacoreBought refreshes research and emits OnAccountChange locally.
        if (settlement.Entries.LastOrDefault(entry => entry.OwnerId == characterId && entry.AccountKey == 1000) is { } cash)
            sessions.Of(characterId)?.SendNotification("OnDatacoreBought", "clientID",
                new Eve.Marshal.PyInt(characterId), new Eve.Marshal.PyInt(agentId), new Eve.Marshal.PyReal((double)cash.Balance));
        return new AgentDatacorePurchase(AgentDatacoreRefusal.None, quantity);
    }

    private static int AgentTypeId(JsonElement doc) =>
        doc.TryGetProperty("agent", out var agent) && agent.TryGetProperty("agentTypeID", out var type) &&
        type.ValueKind == JsonValueKind.Number ? type.GetInt32() : 0;

    /// <summary>The skill type ids an NPC character offers (npcCharacters.skills), empty when it offers none.</summary>
    private static IReadOnlyList<long> Skills(JsonElement doc) =>
        doc.TryGetProperty("skills", out var skills) && skills.ValueKind == JsonValueKind.Array
            ? skills.EnumerateArray()
                .Where(skill => skill.TryGetProperty("typeID", out var id) && id.ValueKind == JsonValueKind.Number)
                .Select(skill => skill.GetProperty("typeID").GetInt64())
                .ToArray()
            : [];

    private static long? RequiredSkill(JsonElement doc)
    {
        if (!doc.TryGetProperty("dogmaAttributes", out var attributes)) return null;
        foreach (var attribute in attributes.EnumerateArray())
        {
            if (attribute.TryGetProperty("attributeID", out var id) && id.GetInt32() == RequiredSkillAttribute &&
                attribute.TryGetProperty("value", out var value))
                return (long)Math.Round(value.GetDouble());
        }
        return null;
    }
}
