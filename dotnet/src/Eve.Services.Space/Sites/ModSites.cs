using System.Text.Json.Nodes;
using Eve.Content;
using Eve.Dungeons;
using Eve.Events;
using Eve.Scheduler;

namespace Eve.Services.Space.Sites;

public sealed partial class CosmicSiteDirector
{
    private const string EntryJob = "site.mod.entry";

    public async Task<SiteRecord?> PlaceDesignAsync(string modId, int system, string name, DungeonDesign design,
        long expiresMs, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (expiresMs <= Now || (BandOf(system) is null && WormholeClassOf(system) is null) ||
            Rooms is not SiteRooms rooms || _templates.All.FirstOrDefault(t => t.Gated) is not { } basis)
            return null;
        // Retain an installed scanner identity. All room content comes from the submitted snapshot.
        var snapshot = DungeonDesign.Parse(design.ToJson());
        await rooms.Director.ValidateDesignAsync(basis.DungeonId, snapshot, token);
        if (snapshot.Groups.Count == 0)
            throw new InvalidDataException("A combat site needs at least one NPC group.");
        var template = new SiteTemplate($"mod-{modId}-{Guid.NewGuid():N}", basis.DungeonId, name,
            SiteTemplate.Anomaly, "combat", basis.Difficulty, [], basis.ArchetypeId, basis.FactionId,
            basis.DungeonNameId, basis.EntryObjectTypeId, [], []) { Gated = true };
        return await PublishAsync(system, template, name, expiresMs, token, modId, snapshot);
    }

    public async Task<int?> RemoveModSiteAsync(string modId, long id, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modId);
        await using var connection = await _source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        if (await _content.GetForUpdateAsync(connection, transaction, id, token) is not { State: "active" } instance ||
            SiteRecord.Of(instance) is not { } site || (string?)JsonNode.Parse(instance.DataJson)?["modId"] != modId)
            return null;
        if (await _content.FindAsync(connection, transaction, Waves.DungeonWaveDirector.Kind, $"site:{id}", token) is { } child)
            await _content.AbandonAsync(connection, transaction, child, "mod site removed", token);
        await _content.AbandonAsync(connection, transaction, id, "mod site removed", token);
        await transaction.CommitAsync(token);
        _scheduler.Wake();
        return site.SolarSystemId;
    }

    public async Task RemoveMissingModsAsync(IReadOnlySet<string> loaded, CancellationToken token)
    {
        foreach (var kind in new[] { SiteTemplate.Anomaly, SiteTemplate.Signature })
            foreach (var instance in await _content.ActiveByKindAsync(kind, token))
                if (JsonNode.Parse(instance.DataJson)?["modId"]?.GetValue<string>() is { } owner && !loaded.Contains(owner))
                    await RemoveModSiteAsync(owner, instance.Id, token);
    }

    private void AttachModSites(EventBus events)
    {
        _scheduler.Register(EntryJob, async (job, token) =>
        {
            var id = job.Payload<long>();
            if (await _content.GetForUpdateAsync(job.Connection, job.Transaction, id, token) is not { State: "active" } instance ||
                SiteRecord.Of(instance) is not { } site || Rooms is not SiteRooms rooms ||
                JsonNode.Parse(instance.DataJson) is not JsonObject data || data["modId"]?.GetValue<string>() is not { } owner)
                return;
            if (!await rooms.Director.HasVisitorAsync(site.SolarSystemId, site.Position, token))
            {
                job.RunAgainAt(job.NowMs + 1000);
                return;
            }
            await events.PublishAsync(job.Connection, job.Transaction, $"mod.{owner}.site",
                new { site.InstanceId, site.SolarSystemId, site.Code, site.Name, state = "entered" }, $"site:{id}", token);
        });
        events.Subscribe("site.mod.end", [
            "content.anomaly.completed", "content.anomaly.expired", "content.anomaly.abandoned", "content.anomaly.failed",
            "content.signature.completed", "content.signature.expired", "content.signature.abandoned", "content.signature.failed",
        ], async (context, token) =>
        {
            var ended = context.Event.Json();
            if (!ended.TryGetProperty("data", out var data) || !data.TryGetProperty("modId", out var mod)
                || mod.GetString() is not { } owner) return;
            var instanceId = ended.GetProperty("instanceId").GetInt64();
            var solarSystemId = ended.GetProperty("owner").GetInt32();
            var code = data.GetProperty("targetID").GetString();
            var name = data.GetProperty("name").GetString();
            async Task SendAsync(string state) =>
                await events.PublishAsync(context.Connection, context.Transaction, $"mod.{owner}.site",
                    new { instanceId, solarSystemId, code, name, state }, $"site:{instanceId}", token);
            if (context.Event.Topic.EndsWith(".completed", StringComparison.Ordinal))
                await SendAsync("cleared");
            await SendAsync("ended");
        });
    }
}
