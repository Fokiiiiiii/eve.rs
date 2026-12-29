using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Content;
using Eve.Events;
using Npgsql;

namespace Eve.Services.Space.Sites;

/// <summary>
/// What a capital ship and the relay bring to a C5 or C6 wormhole site; the table is made by <c>tools/dev/extract-wormhole-escalations.py</c>.
/// <see cref="CapitalNpcs"/> has the number of ships for each site that escalates.
/// </summary>
public sealed record SiteEscalationRules(
    IReadOnlyList<int> ShipGroups, double RangeMeters, string CapitalProfile, string RelayProfile, string DrifterProfile, string ResponseProfile,
    IReadOnlyDictionary<string, int> CapitalNpcs)
{
    public static SiteEscalationRules Load()
    {
        using var stream = typeof(SiteEscalationRules).Assembly.GetManifestResourceStream("wormhole-escalations.json")
            ?? throw new InvalidOperationException("wormhole-escalations.json is not in the assembly");
        return JsonSerializer.Deserialize<SiteEscalationRules>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("wormhole-escalations.json is empty");
    }
}

/// <summary>
/// The escalations of the C5 and C6 wormhole sites. The first capital ship that comes near a site brings a group of Sleepers, once per site. When the last wave is destroyed a
/// relay appears, and the first attack on it brings a Drifter: the stronger one when a capital escalated the site before its second wave and is still there. None of these ships
/// counts for a wave, and they stay when the site is done.
/// </summary>
public sealed class SiteEscalations(NpgsqlDataSource source, CosmicSiteDirector director, ContentRuntime content, SpaceSessions space, SiteEscalationRules rules)
{
    public const string SubscriberName = "site.escalations";

    /// <summary>The field of a site's data that is set when a capital escalated it: whether that was before the second wave.</summary>
    public const string EscalatedField = "escalatedEarly";

    /// <summary>How often the capital ships in space are looked at.</summary>
    public static readonly TimeSpan Watch = TimeSpan.FromSeconds(5);

    private readonly HashSet<int> _capitals = [.. rules.ShipGroups];
    private const string RelayField = "wormholeRelay";
    private const string CapitalShipsField = "capitalGuestIds";
    private const string AwaitingAttack = "awaitingAttack";
    private const string Drifter = "drifter";
    private const string Response = "response";
    private const string Finished = "finished";
    private readonly Dictionary<long, long> _relays = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Register(EventBus events) => events.Subscribe(SubscriberName,
        ["content.anomaly.objective_completed", "content.signature.objective_completed", "npc.killed"],
        async (context, token) =>
        {
            if (context.Event.Topic == "npc.killed") await RecordCapitalGuestDeathAsync(context, token);
            else await OnObjectiveCompletedAsync(context.Event.Json(), token);
        });

    /// <summary>Restores pending relays and brings the escalation of every site that a capital ship is near.</summary>
    public async Task WatchCapitalsAsync(CancellationToken cancellationToken = default)
    {
        await RestoreRelaysAsync(cancellationToken);
        foreach (var system in space.SystemsWithSitePilots())
        {
            foreach (var site in await director.ActiveAsync((int)system, cancellationToken))
            {
                if (!rules.CapitalNpcs.TryGetValue(site.TemplateId, out var count) ||
                    await content.GetAsync(site.InstanceId, cancellationToken) is not { } instance) continue;
                if (EscalatedEarly(instance) is null &&
                    await space.IsShipOfNearAsync((int)system, _capitals, site.Position, rules.RangeMeters, cancellationToken))
                    await EscalateAsync(site, count, cancellationToken);
                await ReconcileCapitalGuestsAsync(site, cancellationToken);
            }
        }
    }

    private async Task EscalateAsync(SiteRecord site, int count, CancellationToken cancellationToken)
    {
        var active = (await content.ObjectivesOfAsync(site.InstanceId, cancellationToken)).FirstOrDefault(objective => objective.State == "active");
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (await content.GetForUpdateAsync(connection, transaction, site.InstanceId, cancellationToken) is not { State: "active" } instance || EscalatedEarly(instance) is not null)
        {
            return;
        }
        var data = JsonNode.Parse(instance.DataJson) as JsonObject ?? [];
        var ids = await space.ReserveSiteGuestIdsAsync(count, cancellationToken);
        data[EscalatedField] = active is { Index: 0 };
        data[CapitalShipsField] = new JsonArray(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        await content.UpdateDataAsync(connection, transaction, site.InstanceId, data, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task ReconcileCapitalGuestsAsync(SiteRecord site, CancellationToken token)
    {
        if (space.Events is not { } events) throw new InvalidOperationException("Persistent site guests require the event bus.");
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await content.GetForUpdateAsync(connection, transaction, site.InstanceId, token) is not { State: "active" } instance)
            return;
        var data = JsonNode.Parse(instance.DataJson)!.AsObject();
        if (data[CapitalShipsField] is not JsonArray stored) return;
        var ids = stored.Select(node => node!.GetValue<long>()).ToArray();
        var missing = ids.Where(id => !space.TracksSiteRelay(id)).ToArray();
        if (missing.Length == 0) return;
        var pending = await events.PendingEntityIdsAsync(connection, transaction,
            [(SpaceSessions.NpcDeathSubscriber, SpaceSessions.NpcDeathTopic, "kill.shipId"),
             (SubscriberName, "npc.killed", "shipId")], missing, token, includeDeadLetters: true);
        var restore = missing.Where(id => !pending.Contains(id)).ToArray();
        if (restore.Length > 0)
            await space.SpawnSiteGuestsAsync(site.SolarSystemId, site.Position, rules.CapitalProfile, restore.Length, false, token,
                reservedShipIds: restore, guestSiteId: site.InstanceId);
        await transaction.CommitAsync(token);
    }

    private async Task RecordCapitalGuestDeathAsync(EventContext context, CancellationToken token)
    {
        var payload = context.Event.Json();
        if (!payload.TryGetProperty("guestSite", out var site) || site.ValueKind != JsonValueKind.Number || !site.TryGetInt64(out var siteId) || siteId <= 0 ||
            !payload.TryGetProperty("shipId", out var ship) || ship.ValueKind != JsonValueKind.Number || !ship.TryGetInt64(out var shipId) || shipId <= 0)
            return;
        if (await content.GetForUpdateAsync(context.Connection, context.Transaction, siteId, token) is not { } instance)
            return;
        var data = JsonNode.Parse(instance.DataJson)!.AsObject();
        if (data[CapitalShipsField] is not JsonArray ships) return;
        var found = ships.FirstOrDefault(node => node?.GetValue<long>() == shipId);
        if (found is null) return;
        ships.Remove(found);
        await content.UpdateDataAsync(context.Connection, context.Transaction, siteId, data, token);
    }

    /// <summary>The last wave of a site is done: its relay appears, when a pilot is there to see it.</summary>
    public async Task OnObjectiveCompletedAsync(JsonElement completed, CancellationToken cancellationToken = default)
    {
        if (!completed.TryGetProperty("instanceId", out var id) || !completed.TryGetProperty("objective", out var objective)
            || await content.GetAsync(id.GetInt64(), cancellationToken) is not { } instance || SiteRecord.Of(instance) is not { } site
            || !rules.CapitalNpcs.ContainsKey(site.TemplateId) || director.Templates.ById(site.TemplateId) is not { } template
            || objective.GetString() != $"wave{template.Waves.Count}")
        {
            return;
        }
        await using (var connection = await source.OpenConnectionAsync(cancellationToken))
        await using (var transaction = await connection.BeginTransactionAsync(cancellationToken))
        {
            if (await content.GetForUpdateAsync(connection, transaction, site.InstanceId, cancellationToken) is not
                { State: "active" or "completed" } locked)
                return;
            var data = JsonNode.Parse(locked.DataJson)!.AsObject();
            if (data[RelayField] is null)
                await SaveRelayStateAsync(connection, transaction, locked.Id, data, AwaitingAttack, cancellationToken);
        }

        await ReconcileRelayAsync(site, cancellationToken);
    }

    internal async Task RestoreRelaysAsync(CancellationToken cancellationToken = default)
    {
        foreach (var instance in await content.PendingWormholeRelaysAsync(space.SystemsWithSitePilots(), cancellationToken))
        {
            if (SiteRecord.Of(instance) is { } site && rules.CapitalNpcs.ContainsKey(site.TemplateId))
                await ReconcileRelayAsync(site, cancellationToken);
        }
    }

    private async Task ReconcileRelayAsync(SiteRecord site, CancellationToken token)
    {
        if (!space.HasPilotsIn(site.SolarSystemId))
            return;
        await _gate.WaitAsync(token);
        try
        {
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            if (await content.GetForUpdateAsync(connection, transaction, site.InstanceId, token) is not
                { State: "active" or "completed" } instance)
                return;
            var data = JsonNode.Parse(instance.DataJson)!.AsObject();
            switch ((string?)data[RelayField])
            {
                case AwaitingAttack:
                    if (_relays.TryGetValue(site.InstanceId, out var existing) && space.TracksSiteRelay(existing))
                        return;
                    if (await space.SpawnSiteGuestsAsync(site.SolarSystemId, site.Position, rules.RelayProfile, 1, true, token,
                            () => RecordRelayAttackAsync(site)) is [var relay])
                        _relays[site.InstanceId] = relay;
                    break;
                case Drifter or Response:
                    var profile = (string?)data[RelayField] == Response ? rules.ResponseProfile : rules.DrifterProfile;
                    if (await space.SpawnSiteGuestsAsync(site.SolarSystemId, site.Position, profile, 1, false, token) is [_])
                        await SaveRelayStateAsync(connection, transaction, site.InstanceId, data, Finished, token);
                    break;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RecordRelayAttackAsync(SiteRecord site)
    {
        var token = CancellationToken.None;
        await _gate.WaitAsync(token);
        try
        {
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            if (await content.GetForUpdateAsync(connection, transaction, site.InstanceId, token) is not
                { State: "active" or "completed" } instance)
                return;
            var data = JsonNode.Parse(instance.DataJson)!.AsObject();
            if ((string?)data[RelayField] != AwaitingAttack)
                return;

            var stronger = EscalatedEarly(instance) == true &&
                await space.IsShipOfNearAsync(site.SolarSystemId, _capitals, site.Position, rules.RangeMeters, token);
            await SaveRelayStateAsync(connection, transaction, site.InstanceId, data, stronger ? Response : Drifter, token);
            _relays.Remove(site.InstanceId);
        }
        finally
        {
            _gate.Release();
        }
        await ReconcileRelayAsync(site, token);
    }

    private async Task SaveRelayStateAsync(
        NpgsqlConnection connection, NpgsqlTransaction transaction, long instanceId, JsonObject data, string state, CancellationToken token)
    {
        data[RelayField] = state;
        await content.UpdateDataAsync(connection, transaction, instanceId, data, token);
        await transaction.CommitAsync(token);
    }

    private static bool? EscalatedEarly(ContentInstance instance)
    {
        using var data = JsonDocument.Parse(instance.DataJson);
        return data.RootElement.TryGetProperty(EscalatedField, out var early) ? early.GetBoolean() : null;
    }
}
