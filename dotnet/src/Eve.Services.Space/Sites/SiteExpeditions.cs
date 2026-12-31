using Eve.Content;
using Eve.Dungeons;
using Eve.Events;
using Eve.Marshal;
using Eve.Services.Core;
using Eve.Services.Space.Waves;
using Eve.Universe;

namespace Eve.Services.Space.Sites;

/// <summary>Grants character-owned dungeon instances from completed sites with an authored expedition award.</summary>
public sealed class SiteExpeditions(
    ContentRuntime content,
    DungeonWaveDirector waves,
    SiteTemplates templates,
    DungeonCatalog dungeons,
    StargateGraph gates,
    SolarSystemCatalog systems,
    Func<int, CancellationToken, Task<double[]?>> starPosition,
    Func<CancellationToken, Task<IReadOnlyDictionary<long, long>>> dungeonNameIds,
    Func<long> now,
    Action<long, long?, PyValue?> notify)
{
    public void Register(EventBus events)
    {
        events.Subscribe("site.expeditions.award", ["content.anomaly.completed", "content.signature.completed"], AwardAsync);
        events.Subscribe("site.expeditions.closed", ["content.dungeon.completed", "content.dungeon.expired",
            "content.dungeon.failed", "content.dungeon.abandoned"], (context, _) =>
        {
            var ended = context.Event.Json();
            if (ended.GetProperty("data").TryGetProperty("expedition", out var expedition) &&
                expedition.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                var character = ended.GetProperty("owner").GetInt64();
                context.AfterCommit(_ =>
                {
                    notify(character, null, null);
                    return Task.CompletedTask;
                });
            }
            return Task.CompletedTask;
        });
    }

    private async Task AwardAsync(EventContext context, CancellationToken cancellationToken)
    {
        var completed = context.Event.Json();
        if (!completed.TryGetProperty("finalBlowCharacterId", out var killer) || killer.GetInt64() <= 0 ||
            completed.GetProperty("definition").GetString() is not { } definition ||
            !definition.StartsWith(CosmicSiteDirector.DefinitionPrefix, StringComparison.Ordinal) ||
            templates.ById(definition[CosmicSiteDirector.DefinitionPrefix.Length..]) is not
                { ExpeditionAward: { } award, DungeonNameId: > 0 } source)
            return;

        var sourceInstance = completed.GetProperty("instanceId").GetInt64();
        var key = FormattableString.Invariant($"expedition:{sourceInstance}");
        if (award.Chance is not (> 0 and <= 1) || SiteSeed.Fraction(key + ":roll") >= award.Chance ||
            dungeons.GetDungeon(award.DestinationDungeonId) is not DungeonFound { Dungeon: { Difficulty: { } difficulty } })
            return;

        var destinations = gates.Neighbors(completed.GetProperty("owner").GetInt32())
            .Where(id => systems.Get(id) is { Security: >= 0.45 }).Order().ToArray();
        if (destinations.Length == 0) return;
        var system = destinations[(int)(SiteSeed.Hash(key + ":system") % (uint)destinations.Length)];
        if (await starPosition(system, cancellationToken) is not { Length: 3 } origin ||
            origin.Any(axis => !double.IsFinite(axis)))
            return;

        var destinationName = award.DestinationNameId
            ?? (await dungeonNameIds(cancellationToken)).GetValueOrDefault(award.DestinationDungeonId);
        if (destinationName <= 0) return;
        var angle = Math.Tau * SiteSeed.Fraction(key + ":angle");
        var radius = 15_000_000_000d + 5_000_000_000d * SiteSeed.Fraction(key + ":radius");
        double[] position = [origin[0] + radius * Math.Cos(angle), origin[1], origin[2] + radius * Math.Sin(angle)];
        var character = killer.GetInt64();
        var info = new DungeonExpedition(source.DungeonId, source.DungeonNameId.Value, destinationName,
            source.FactionId.GetValueOrDefault(), difficulty, award.JournalEntryTemplateId);
        if (await waves.GrantExpeditionAsync(context.Connection, context.Transaction, character, sourceInstance, system,
            position, award.DestinationDungeonId, info, cancellationToken) is { Created: true } started)
        {
            context.AfterCommit(_ =>
            {
                if (info.JournalEntryTemplateId is > 0)
                    notify(character, started.Id, null);
                else
                    notify(character, null, ExpeditionTransmission(started.Id, system, destinationName));
                return Task.CompletedTask;
            });
        }
    }

    // Telecom shows the destination and adds the Agency link for an escalation even without a journal entry.
    private static PyValue ExpeditionTransmission(long instanceId, int systemId, long destinationNameId) =>
        Py.KeyVal(
            ("header", new PyLong(destinationNameId)),
            ("text", new PyStr("")),
            ("icon", new PyStr("")),
            ("hasDungeonWarp", PyBool.True),
            ("rec", Py.KeyVal(("rec", Py.KeyVal(
                ("pathStep", new PyInt(1)),
                ("instanceID", new PyLong(instanceId)),
                ("solarSystemID", new PyInt(systemId)))))));

    public async ValueTask<PyValue?> ReadAsync(ClientSession session, CancellationToken token)
    {
        var rows = new List<PyValue>();
        if (session.CharacterId is > 0 and var character)
        {
            var clock = now();
            foreach (var instance in await content.ActiveOfAsync(DungeonWaveDirector.Kind, character, token))
            {
                if (instance.ExpiresMs is { } expires && expires > clock &&
                    instance.Data<DungeonInstanceData>() is { Expedition: { } expedition } dungeon)
                {
                    rows.Add(new PyList([
                        new PyLong(instance.Id),
                        Py.KeyVal(("instanceID", new PyLong(instance.Id)), ("destDungeonID", new PyLong(dungeon.DungeonID)),
                            ("solarSystemID", new PyInt(dungeon.SolarSystemId))),
                        Py.KeyVal(("dungeonID", new PyLong(expedition.SourceDungeonId)),
                            ("dungeonNameID", new PyLong(expedition.SourceNameId))),
                        Py.KeyVal(("dungeonID", new PyLong(dungeon.DungeonID)),
                            ("dungeonNameID", new PyLong(expedition.DestinationNameId)),
                            ("factionID", new PyInt(expedition.FactionId)), ("difficulty", new PyInt(expedition.Difficulty))),
                        expedition.JournalEntryTemplateId is { } transmission ? new PyLong(transmission) : PyNone.Instance,
                        new PyLong(Py.FileTimeFromUnixMs(expires)),
                    ]));
                }
            }
        }
        return DungeonExplorationMgrService.EscalatingPathRowset(rows);
    }

    public async Task<WarpCoordinates?> WarpAsync(long character, long instanceId, int system, CancellationToken token)
    {
        if (await content.GetAsync(instanceId, token) is
                { Kind: DungeonWaveDirector.Kind, State: "active", ExpiresMs: { } expires } instance &&
            instance.Owner == character && expires > now() &&
            instance.Data<DungeonInstanceData>() is { Expedition: not null, Origin: [var x, var y, var z] } dungeon &&
            dungeon.SolarSystemId == system)
            return new WarpCoordinates(system, x, y, z);
        return null;
    }
}
