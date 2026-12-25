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
    private readonly HashSet<long> _relays = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Register(EventBus events) => events.Subscribe(SubscriberName, ["content.anomaly.objective_completed", "content.signature.objective_completed"],
        (context, token) => OnObjectiveCompletedAsync(context.Event.Json(), token));

    /// <summary>Brings the escalation of every site that a capital ship is near.</summary>
    public async Task WatchCapitalsAsync(CancellationToken cancellationToken = default)
    {
        foreach (var system in space.SystemsWithShipsOf(_capitals))
        {
            foreach (var site in await director.ActiveAsync(system, cancellationToken))
            {
                if (rules.CapitalNpcs.TryGetValue(site.TemplateId, out var count)
                    && await content.GetAsync(site.InstanceId, cancellationToken) is { } instance && EscalatedEarly(instance) is null
                    && await space.IsShipOfNearAsync(system, _capitals, site.Position, rules.RangeMeters, cancellationToken))
                {
                    await EscalateAsync(site, count, cancellationToken);
                }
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
        data[EscalatedField] = active is { Index: 0 };
        await content.UpdateDataAsync(connection, transaction, site.InstanceId, data, cancellationToken);
        // the mark is stored only when the ships came
        if ((await space.SpawnSiteGuestsAsync(site.SolarSystemId, site.Position, rules.CapitalProfile, count, false, cancellationToken)).Count > 0)
        {
            await transaction.CommitAsync(cancellationToken);
        }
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
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // an event can be delivered twice
            if (_relays.Contains(site.InstanceId)
                || await space.SpawnSiteGuestsAsync(site.SolarSystemId, site.Position, rules.RelayProfile, 1, true, cancellationToken) is not [var relay])
            {
                return;
            }
            _relays.Add(site.InstanceId);
            space.OnFirstAttack(relay, () => BringDrifterAsync(site, EscalatedEarly(instance) == true));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task BringDrifterAsync(SiteRecord site, bool escalatedEarly)
    {
        var response = escalatedEarly && await space.IsShipOfNearAsync(site.SolarSystemId, _capitals, site.Position, rules.RangeMeters, CancellationToken.None);
        await space.SpawnSiteGuestsAsync(site.SolarSystemId, site.Position, response ? rules.ResponseProfile : rules.DrifterProfile, 1, false, CancellationToken.None);
    }

    private static bool? EscalatedEarly(ContentInstance instance)
    {
        using var data = JsonDocument.Parse(instance.DataJson);
        return data.RootElement.TryGetProperty(EscalatedField, out var early) ? early.GetBoolean() : null;
    }
}
