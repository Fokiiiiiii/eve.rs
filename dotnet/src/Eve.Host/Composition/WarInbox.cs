using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Events;
using Eve.Relations;
using Eve.Scheduler;
using Eve.Services;
using static Eve.Host.Persistence.Billing.CharacterBillNotifications;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private const string FightingLegal = "war.fighting_legal";

    private void SubscribeWarInbox()
    {
        foundations.Events.Subscribe("war.inbox", ["relation.war.changed"], WarChangedAsync);
        foundations.Events.Subscribe("war.ally-expiry", ["relation.war.ally.ended"], AllyExpiredAsync);
        foundations.Scheduler.Register(FightingLegal, async (job, token) =>
        {
            var warId = job.Payload<long>();
            var war = await foundations.Relations.GetByIdAsync(warId, job.Connection, job.Transaction, token);
            if (war is not { Kind: "war" }) return;
            var attrs = war.Attrs<JsonElement>();
            var started = WarRelationTimes.ReadUnixMs(attrs, "timeStarted");
            var at = foundations.Scheduler.Now;
            if (started is null || started > at || war.UntilMs <= at || WarRelationTimes.ReadUnixMs(attrs, "timeFinished") <= at ||
                WarRelationTimes.ReadLong(attrs, "mutual") == 1 || WarRelationTimes.ReadLong(attrs, "fightingLegalNotified") == 1)
                return;
            await foundations.Events.PublishOnceInTransactionAsync(job.Connection, job.Transaction, FightingLegal,
                war, $"war:{warId}:legal", token);
        });
        foundations.Events.Subscribe("war.fighting-legal.inbox", [FightingLegal], async (context, token) =>
        {
            var war = context.Event.Payload<Relation>()!;
            await NotifyWarOwnersAsync([war.Object], war.Subject, 28, new JsonObject
            {
                ["againstID"] = war.Object, ["declaredByID"] = war.Subject, ["cost"] = 0,
            }, $"war:{war.Id}:legal", token, context);
        });
    }

    private async Task AllyExpiredAsync(EventContext context, CancellationToken token)
    {
        var change = context.Event.Payload<RelationChange>()!;
        if (change.Reason != "expired" || change.OldAttrs is not { } attrs)
            return;

        var relations = foundations.Relations;
        var war = await relations.GetByIdAsync(change.Object, context.Connection, context.Transaction, token);
        var attacker = war?.Subject ?? WarRelationTimes.ReadLong(attrs, "aggressorID");
        var defender = war?.Object ?? WarRelationTimes.ReadLong(attrs, "defenderID");
        if (attacker is not > 0 || defender is not > 0)
            return;

        var finished = WarRelationTimes.ReadLong(attrs, "timeFinished") ?? Py.FileTimeFromUnixMs(context.Event.OccurredMs);
        // notificationconst.py: notificationTypeAllyContractCancelled.
        await NotifyWarOwnersAsync([attacker.Value, defender.Value, change.Subject], attacker.Value, 109, new JsonObject
        {
            ["aggressorID"] = attacker.Value, ["defenderID"] = defender.Value, ["timeFinished"] = FiletimeLong(finished),
        }, $"war-ally-ended:{change.RelationId}:{finished}", token, context);

        if (war is not null)
        {
            context.AfterCommit(ct => Eve.Services.Corporations.WarRegistryService.NotifyAllyExpiredAsync(
                relations, characterSessions, war.Id, change.Subject, ct));
        }
    }

    private async Task WarChangedAsync(EventContext context, CancellationToken token)
    {
        var change = context.Event.Payload<RelationChange>()!;
        if (change.NewAttrs is not { } attrs || change.Reason is not
            ("declared" or "mutual" or "mutual invitation accepted" or "mutual retracted" or
             "alliance-inherited" or "alliance-ally-inherited" or "war-unpaid-bill")) return;

        var attacker = change.Subject;
        var defender = change.Object;
        var key = $"war:{change.RelationId}";
        var data = new JsonObject { ["declaredByID"] = attacker, ["againstID"] = defender };
        if (change.Reason == "declared")
        {
            if (WarRelationTimes.ReadLong(attrs, "declaredByCharacterID") is { } actor)
                await NotifyWarOwnersAsync([attacker], actor, 121, new JsonObject
                {
                    ["charID"] = actor, ["entityID"] = attacker, ["defenderID"] = defender,
                }, $"{key}:121", token, context);

            if (WarRelationTimes.ReadLong(attrs, "timeDeclared") is not { } declared ||
                WarRelationTimes.ReadLong(attrs, "timeStarted") is not { } started) return;
            data["timeDeclared"] = FiletimeLong(declared);
            data["timeStarted"] = FiletimeLong(started);
            data["cost"] = 0;
            data["hostileState"] = started <= Py.FileTimeFromUnixMs(context.Event.OccurredMs) ? 1 : 0;
            data["delayHours"] = Math.Max(0, started - declared) / TimeSpan.TicksPerHour;
            if (WarRelationTimes.ReadLong(attrs, "warHQID") is { } id &&
                await structureStore.GetAsync(context.Connection, context.Transaction, id, false, token) is { } hq)
            {
                data["warHQ"] = hq.Name;
                data["warHQ_IdType"] = new JsonArray(id, hq.TypeId);
            }
            await foundations.Scheduler.ScheduleAsync(context.Connection, context.Transaction,
                new JobSpec(FightingLegal, WarRelationTimes.ReadUnixMs(attrs, "timeStarted")!.Value)
                {
                    Key = key, Payload = change.RelationId, OnDuplicate = OnDuplicate.Replace,
                }, token);
            var allianceDefender = await corporations.AllianceAsync(defender, token) is { Deleted: false };
            var type = allianceDefender ? 225 : 224;
            await NotifyWarOwnersAsync([defender], attacker, type, data, $"{key}:{type}", token, context);
            await NotifyWarOwnersAsync([attacker, defender], attacker, 232, data, $"{key}:232", token, context);
            return;
        }

        if (change.Reason == "mutual invitation accepted")
        {
            var allianceDefender = await corporations.AllianceAsync(defender, token) is { Deleted: false };
            var type = allianceDefender ? 5 : 27;
            data["cost"] = 0;
            if (WarRelationTimes.ReadLong(attrs, "timeStarted") is { } started)
                data["hostileState"] = started <= Py.FileTimeFromUnixMs(context.Event.OccurredMs) ? 1 : 0;
            await NotifyWarOwnersAsync([defender], attacker, type, data, $"{key}:{type}", token, context);
        }

        if (change.Reason is "mutual" or "mutual invitation accepted" or "mutual retracted")
        {
            var retract = change.Reason == "mutual retracted";
            var actorKey = retract ? "retractedByCharacterID" : change.Reason == "mutual" ? "mutualByCharacterID" : "declaredByCharacterID";
            if (WarRelationTimes.ReadLong(attrs, actorKey) is { } actor)
            {
                var type = retract ? 125 : 124;
                foreach (var side in new[] { attacker, defender })
                    await NotifyWarOwnersAsync([side], actor, type, new JsonObject
                    {
                        ["charID"] = actor, ["enemyID"] = side == attacker ? defender : attacker,
                    }, $"{key}:{type}:{side}", token, context);
            }
            if (!retract) return;
        }

        var participants = new HashSet<long> { attacker, defender };
        if (attrs.TryGetProperty("allies", out var allies) && allies.ValueKind == JsonValueKind.Object)
            foreach (var entry in allies.EnumerateObject())
                if (long.TryParse(entry.Name, out var id) && id > 0) participants.Add(id);
        foreach (var ally in await foundations.Relations.ToAsync(RelationKinds.WarAlly.Name, change.RelationId,
                     context.Connection, context.Transaction, token))
            participants.Add(ally.Subject);

        if (change.Reason == "mutual retracted")
        {
            // The older defender notice is still registered in notificationconst.py.
            var legacyType = await corporations.AllianceAsync(defender, token) is { Deleted: false } ? 7 : 30;
            await NotifyWarOwnersAsync([defender], attacker, legacyType, data, $"{key}:{legacyType}", token, context);
            if (WarRelationTimes.ReadLong(attrs, "retractedBy") is { } sender)
                await NotifyWarOwnersAsync([.. participants], sender, 238, data, $"{key}:238", token, context);
            return;
        }

        if (change.Reason == "war-unpaid-bill")
        {
            // notifications/common/formatters/war.py: ConcordRetractsWar.
            if (WarRelationTimes.ReadLong(attrs, "timeFinished") is { } endDate)
            {
                data["endDate"] = FiletimeLong(endDate);
                await NotifyWarOwnersAsync([.. participants], attacker, 239, data, $"{key}:239", token, context);
            }
            return;
        }

        var asAlly = change.Reason == "alliance-ally-inherited";
        if (WarRelationTimes.ReadLong(attrs, asAlly ? "inheritedAllyAllianceID" : "inheritedFromAllianceID") is not { } alliance ||
            WarRelationTimes.ReadLong(attrs, asAlly ? "inheritedAllyCorporationID" : "inheritedFromCorporationID") is not { } quitter) return;
        data["allianceID"] = alliance;
        data["quitterID"] = quitter;
        data["opponentID"] = quitter == attacker ? defender : attacker;
        var inherited = asAlly ? 236 : 235;
        await NotifyWarOwnersAsync([.. participants], alliance, inherited, data,
            $"{key}:{inherited}:{context.Event.Id}", token, context);
    }
}
