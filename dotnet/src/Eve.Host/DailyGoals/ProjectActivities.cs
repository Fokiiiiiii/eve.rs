using Eve.Corporations;
using Eve.Dungeons;
using Eve.Events;
using Eve.FactionWarfare;
using Eve.Host.PublicGateway;
using Eve.Inventory;
using Eve.Modding;
using Eve.Sde;
using Eve.Services.Core;
using Eve.Services.Crimewatch;
using Eve.Services.Space;
using Eve.Ships;
using Eve.Wallet;

namespace Eve.Host.DailyGoals;

internal sealed class ProjectActivities(CorporationStore corporations, ItemTypeCatalog types, Lazy<Task<IReadOnlyList<SdeRow>>> systems,
    Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyDictionary<long, decimal>>> prices)
{
    private readonly Lazy<Task<Dictionary<long, SdeRow>>> _locations = new(async () => (await systems.Value).ToDictionary(r => r.Key));
    private readonly Lazy<Dictionary<long, long>> _archetypes = new(() =>
        DungeonCatalog.LoadEmbedded().Dungeons.ToDictionary(d => d.DungeonID, d => d.ArchetypeID ?? 0));

    public void Subscribe(EventBus events) =>
        events.Subscribe("corporation.project.activities",
            [OreMinedEvent.Topic, SalvageWreckedEvent.Topic, GameTopics.NpcKilled, IndustryJobEvents.Changed, LoyaltyPointStore.CreditTopic,
             FwComplexDirector.ResolvedTopic, ShipKillmailEvent.Topic, ShipDamageEvent.Topic], RecordAsync);

    public async Task PublishHitsAsync(EventBus events, IReadOnlyList<ShipDamageEvent> hits)
    {
        var methods = await corporations.ActiveProjectMethodsAsync(hits.Select(h => h.CharacterId).Distinct().ToArray());
        var active = methods.Select(m => (m.Character, ProjectContribution.Kind(m.Configuration))).ToHashSet();
        foreach (var hit in hits)
            if (active.Contains((hit.CharacterId, hit.Method)))
                await events.PublishAsync(ShipDamageEvent.Topic, hit, hit.ShipId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private async Task RecordAsync(EventContext context, CancellationToken ct)
    {
        var fact = context.Event;
        Task Add(long character, ProjectContribution activity, long? started = null) => character <= 0 || activity.Amount <= 0 ? Task.CompletedTask :
            corporations.ContributeAsync(context.Connection, context.Transaction, character, started ?? fact.OccurredMs, activity.Count, null, ct);

        async Task<ProjectContribution> Located(ProjectContribution activity)
        {
            var type = activity.Method is 3 or 7 or 8 ? null : await types.GetAsync((int)activity.Type, ct);
            if (!(await _locations.Value.WaitAsync(ct)).TryGetValue(activity.System, out var location))
                return activity with { Group = type?.GroupId ?? 0 };
            return activity with
            {
                Group = type?.GroupId ?? 0,
                Constellation = location.Doc.TryGetProperty("constellationID", out var constellation) ? constellation.GetInt64() : 0,
                Region = location.Doc.TryGetProperty("regionID", out var region) ? region.GetInt64() : 0,
            };
        }

        switch (fact.Topic)
        {
            case OreMinedEvent.Topic:
                var ore = fact.Payload<OreMinedEvent>()!;
                if (ore.YieldKind is "ore" or "ice")
                    await Add(ore.CharacterId, await Located(new(25, ore.Quantity, ore.SolarSystemId, ore.OreTypeId)));
                break;
            case SalvageWreckedEvent.Topic:
                var wreck = fact.Payload<SalvageWreckedEvent>()!;
                await Add(wreck.CharacterId, new(16, 1, wreck.SolarSystemId));
                break;
            case GameTopics.NpcKilled:
                var npc = fact.Payload<NpcKilledEvent>()!;
                await Add(npc.CharacterId, await Located(new(3, 1, npc.SolarSystemId)));
                break;
            case IndustryJobEvents.Changed:
                if (DailyGoalEvents.CountOf(fact) is { } count && fact.Payload<IndustryJobChangedEvent>() is { ManufacturedTypeId: { } product } job)
                    await Add(count.CharacterId, new(14, job.ManufacturedQuantity, Type: product, Facility: job.FacilityId ?? 0,
                        Corporate: job.OwnerId != job.InstallerId));
                break;
            case LoyaltyPointStore.CreditTopic:
                if (DailyGoalEvents.CountOf(fact) is { } credit && fact.Payload<LoyaltyPointChange>() is { Reason: not ("transfer_in" or "exchange_in") } lp)
                    await Add(credit.CharacterId, new(29, credit.Amount, Corporation: lp.IssuerCorpId));
                break;
            case FwComplexDirector.ResolvedTopic:
                var complex = fact.Payload<FwComplexResolution>()!;
                var capture = await Located(new(complex.AttackersWon ? 7 : 8, 1, complex.SolarSystemId,
                    _archetypes.Value.GetValueOrDefault(complex.DungeonId), Faction: complex.OccupierId, AttackingFaction: complex.AttackerId));
                foreach (var winner in complex.WinnerIds.Distinct().Order()) await Add(winner, capture);
                break;
            case ShipDamageEvent.Topic:
                var hit = fact.Payload<ShipDamageEvent>()!;
                await Add(hit.CharacterId, await Located(new(hit.Method, (long)hit.Amount, hit.SolarSystemId, hit.VictimTypeId,
                    Character: hit.VictimId, Corporation: hit.CorporationId, Alliance: hit.AllianceId, Faction: hit.FactionId)), hit.StartedMs);
                break;
            case ShipKillmailEvent.Topic:
                if (fact.Payload<ShipKillmailEvent>() is not { CharacterId: > 0, SelfDestructed: false } loss) break;
                var victim = loss.CharacterId.Value;
                var killer = loss.Attackers.Where(a => a.SourceShipId == loss.KillerShipId).MaxBy(a => a.LastHitOrder);
                if (killer is null || killer.CharacterId == victim) break;
                var hull = await Located(new(27, 1, loss.SolarSystemId, loss.ShipTypeId, Character: victim, Corporation: loss.CorporationId,
                    Alliance: loss.AllianceId, Faction: loss.VictimWarFactionId ?? loss.FactionId));
                var lost = hull with { Method = 18, Character = killer.CharacterId ?? 0, Corporation = killer.CorporationId,
                    Alliance = killer.AllianceId, Faction = killer.WarFactionId ?? killer.FactionId, Capsule = hull.Group == 29 };
                if (killer.CharacterId is > 0 && !lost.Capsule)
                {
                    await Add(killer.CharacterId.Value, hull);
                    await Add(victim, lost);
                }
                var cargo = Contents(loss.Items).ToArray();
                var values = await prices(cargo.Select(i => (long)i.TypeId).Append(loss.ShipTypeId).Distinct().ToArray(), ct);
                var value = PlayerBountyKills.LossValueOf(loss.ShipTypeId, cargo, values);
                await Add(victim, lost with { Method = 30, Amount = (long)decimal.Floor(value) });
                break;
        }
    }

    private static IEnumerable<(int TypeId, long Quantity)> Contents(IEnumerable<ShipDeathItem> items)
    {
        foreach (var item in items)
        {
            if (!item.BlueprintCopy) yield return (item.TypeId, item.QuantityDestroyed + item.QuantityDropped);
            foreach (var nested in Contents(item.Contents)) yield return nested;
        }
    }
}
