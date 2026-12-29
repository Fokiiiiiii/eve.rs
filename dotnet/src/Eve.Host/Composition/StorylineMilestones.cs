using Eve.Agents;
using Eve.Events;
using Eve.Scheduler;
using Eve.Services.Core;
using Eve.Universe;
using Npgsql;

namespace Eve.Host;

internal static class StorylineMilestones
{
    internal const string RetryKind = "agents.storyline.retry";
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);
    private sealed record RetryPayload(AgentMissionChange Completion, long EventId);

    public static void Register(EventBus events, DurableScheduler scheduler, AgentMissionStore store, StorylineCounters counters,
        StorylineOffers offers, MissionStaticCatalog catalog, IReadOnlyDictionary<long, AgentMissionAgentData> agents,
        IReadOnlyDictionary<long, long> factionOfCorporation, Func<long, bool> isTrade,
        Func<StargateGraph?> graphOf, Func<int, decimal?> securityOf, Func<DateTimeOffset> now,
        Func<long, long, AgentMissionContent, CancellationToken, Task<AgentMissionRewards>> quote)
    {
        async Task<bool> IssueAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, AgentMissionChange completion,
            long eventId, Action<Func<CancellationToken, Task>> afterCommit, CancellationToken token)
        {
            if (!agents.TryGetValue(completion.AgentId, out var source) ||
                source.AgentTypeId != AgentMissionKindRules.TypeBasicAgent || source.SolarSystemId is not > 0 or > int.MaxValue ||
                source.Level is < 1 or > 5 || isTrade(completion.MissionId) ||
                catalog.MissionAvailability(completion.MissionId).ArcId is not null ||
                !factionOfCorporation.TryGetValue(source.CorporationId, out var faction) || faction <= 0)
                return true;

            var (completed, offered) = await counters.ReadAsync(connection, transaction, completion.CharacterId, faction, source.Level, token);
            var pending = StorylineCounters.PendingOffers(completed, offered);
            if (pending <= 0) return true;
            var held = await store.ReadAsync(completion.CharacterId, token);
            var active = held.Where(record => record.State is AgentMissionState.Offered or AgentMissionState.Accepted).ToArray();
            var alreadyOffered = active.Count(record => agents.TryGetValue(record.AgentId, out var agent) &&
                StorylineOffers.IsStorylineAgent(agent) && factionOfCorporation.GetValueOrDefault(agent.CorporationId) == faction &&
                (catalog.Level(record.Content.MissionId).Level is not { } level || level == source.Level));
            var missing = pending - alreadyOffered;
            if (missing <= 0) return true;
            var graph = graphOf();
            var sourceSecurity = securityOf((int)source.SolarSystemId.Value);
            if (graph is null || sourceSecurity is null) return false;
            var distances = graph.JumpsFrom((int)source.SolarSystemId.Value);
            var highSec = Security.IsHighSecOrHigher(Security.ClassFromLevel((double)sourceSecurity.Value));
            var occupied = active.Select(record => record.AgentId).ToHashSet();
            var candidates = agents.Values.Where(agent => StorylineOffers.IsStorylineAgent(agent) && !agent.IsInSpace &&
                    agent.BaseLocationId is > 0 && agent.SolarSystemId is > 0 and <= int.MaxValue &&
                    factionOfCorporation.GetValueOrDefault(agent.CorporationId) == faction && !occupied.Contains(agent.AgentId) &&
                    distances.ContainsKey((int)agent.SolarSystemId.Value) &&
                    (!highSec || securityOf((int)agent.SolarSystemId.Value) is { } targetSecurity &&
                        Security.IsHighSecOrHigher(Security.ClassFromLevel((double)targetSecurity))))
                .OrderBy(agent => distances[(int)agent.SolarSystemId!.Value]).ThenBy(agent => agent.AgentId).ToArray();
            foreach (var agent in candidates)
            {
                var content = await offers.PickForLevelAsync(agent, completion.CharacterId, source.Level, token);
                if (content is null) break;
                content = content with { Important = true, Rewards = await quote(completion.CharacterId, agent.AgentId, content, token) };
                AgentMissionChange? issued;
                try
                {
                    var offeredAt = now();
                    issued = await store.OfferInAsync(connection, transaction, completion.CharacterId, agent.AgentId,
                        content, offeredAt, $"storyline:{eventId}:{offeredAt.ToUnixTimeMilliseconds()}:{agent.AgentId}", token);
                }
                catch (AgentMissionRefusedException error) when (error.Reason is "already_offered" or "already_accepted")
                {
                    continue;
                }
                if (issued is null) continue;
                afterCommit(_ =>
                {
                    store.Announce(issued);
                    scheduler.Wake();
                    events.Wake();
                    return Task.CompletedTask;
                });
                if (--missing == 0) return true;
            }
            return false;
        }

        events.Subscribe("agents.storyline-milestone", [AgentMissionStore.CompletedTopic], async (context, token) =>
        {
            var completion = context.Event.Payload<AgentMissionChange>()
                ?? throw new InvalidDataException("The mission completion event is missing.");
            if (await IssueAsync(context.Connection, context.Transaction, completion, context.Event.Id, context.AfterCommit, token)) return;
            var source = agents[completion.AgentId];
            var faction = factionOfCorporation[source.CorporationId];
            await scheduler.ScheduleAsync(context.Connection, context.Transaction,
                new JobSpec(RetryKind, scheduler.Now + (long)RetryDelay.TotalMilliseconds)
                {
                    Key = $"{completion.CharacterId}:{faction}:{source.Level}",
                    Payload = new RetryPayload(completion, context.Event.Id),
                    OnDuplicate = OnDuplicate.Keep,
                }, token);
            context.AfterCommit(_ => { scheduler.Wake(); return Task.CompletedTask; });
        });

        scheduler.Register(RetryKind, async (job, token) =>
        {
            var payload = job.Payload<RetryPayload>() ?? throw new InvalidDataException("The storyline retry payload is missing.");
            if (!await IssueAsync(job.Connection, job.Transaction, payload.Completion, payload.EventId, job.AfterCommit, token))
                job.RunAgainAt(job.NowMs + (long)RetryDelay.TotalMilliseconds);
        });
    }
}
