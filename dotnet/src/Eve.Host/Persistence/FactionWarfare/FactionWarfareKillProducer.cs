using System.Text.Json.Nodes;
using Eve.Characters;
using Eve.Events;
using Eve.FactionWarfare;
using Eve.Host.Persistence.Mail;
using Eve.Services.Space;
using Eve.Wallet;

namespace Eve.Host.Persistence.FactionWarfare;

/// <summary>Records final-blow player kills between combat-enemy FW factions in a warzone in the event's transaction.</summary>
internal sealed class FactionWarfareKillProducer(FwStore store, PgCharacterStore characters, LoyaltyPointStore loyalty,
    Func<long, CancellationToken, ValueTask<(long CorporationId, decimal TaxRate)>> termsOf,
    Func<PersistenceTransactionMailbox?> mailbox, Func<int, CancellationToken, Task<int>> poolForHull)
{
    public const string SubscriberName = "factionwarfare.player-kills";

    public void Subscribe(EventBus events) => events.Subscribe(SubscriberName, [ShipKillmailEvent.Topic], RecordAsync);

    private async Task RecordAsync(EventContext context, CancellationToken cancellationToken)
    {
        var kill = context.Event.Payload<ShipKillmailEvent>()
            ?? throw new InvalidOperationException("The ship killmail event has no payload.");
        if (kill.SelfDestructed || kill.ShipId <= 0 || kill.CharacterId is not > 0 || kill.SolarSystemId <= 0 || kill.OccurredAtMs <= 0 ||
            FwWarzones.WarzoneOf(kill.SolarSystemId) == 0 || kill.KillerShipId <= 0)
            return;

        var finalAttacker = kill.Attackers
            .Where(attacker => attacker.SourceShipId == kill.KillerShipId && attacker.CharacterId is > 0)
            .OrderByDescending(attacker => attacker.LastHitOrder)
            .FirstOrDefault();
        if (finalAttacker?.CharacterId is not > 0)
            return;

        var victim = await characters.GetAsync(kill.CharacterId.Value, cancellationToken);
        var aggressor = await characters.GetAsync(finalAttacker.CharacterId.Value, cancellationToken);
        if (victim is null || aggressor is null || aggressor.Id == victim.Id)
            return;

        var victimFaction = kill.VictimWarFactionId ?? await WarFactionAtAsync(context, victim, kill.OccurredAtMs, cancellationToken);
        var aggressorFaction = finalAttacker.WarFactionId ?? await WarFactionAtAsync(context, aggressor, kill.OccurredAtMs, cancellationToken);
        if (!FwFactions.IsCombatEnemy(aggressorFaction, victimFaction))
            return;

        if (!await store.TryRecordPlayerKillAsync(context.Connection, context.Transaction, kill.ShipId, victim.Id,
                aggressor.Id, kill.OccurredAtMs, cancellationToken))
            return;

        var day = FwRules.DayOf(kill.OccurredAtMs);
        await store.AddPilotDailyAsync(context.Connection, context.Transaction, aggressor.Id, day, 1, 0, cancellationToken);
        await store.AddFactionDailyAsync(context.Connection, context.Transaction, aggressorFaction, day, 1, 0, cancellationToken);
        var corporationId = finalAttacker.CorporationId > 0 ? finalAttacker.CorporationId : aggressor.CorporationId;
        if (corporationId > 0)
            await store.AddCorporationDailyAsync(context.Connection, context.Transaction, corporationId, day, 1, 0, cancellationToken);

        var killLp = await poolForHull(kill.ShipTypeId, cancellationToken);
        if (killLp == 0) return;

        // Damage is aggregated by ship and weapon, not by pilot. Count a pilot only once.
        var issuers = new SortedDictionary<long, long> { [aggressor.Id] = FwFactions.MilitiaCorporationOf(aggressorFaction) };
        foreach (var hits in kill.Attackers.Where(hit => hit.CharacterId is > 0 && hit.DamageDone > 0)
                     .GroupBy(hit => hit.CharacterId!.Value))
        {
            if (hits.Key == victim.Id || hits.Key == aggressor.Id) continue;
            var pilot = await characters.GetAsync(hits.Key, cancellationToken);
            if (pilot is null) continue;
            var faction = hits.MaxBy(hit => hit.LastHitOrder)!.WarFactionId
                ?? await WarFactionAtAsync(context, pilot, kill.OccurredAtMs, cancellationToken);
            if (FwFactions.IsCombatEnemy(faction, victimFaction))
                issuers.Add(pilot.Id, FwFactions.MilitiaCorporationOf(faction));
        }

        var each = Math.DivRem(killLp, issuers.Count, out var remainder);
        foreach (var (pilot, issuer) in issuers)
        {
            var amount = each + (remainder-- > 0 ? 1 : 0);
            if (amount == 0) break;
            var (taxCorporation, taxRate) = await termsOf(pilot, cancellationToken);
            var reference = $"fw-kill:{kill.ShipId}:{pilot}";
            var credit = await loyalty.CreditMemberAsync(context.Connection, context.Transaction, pilot, taxCorporation,
                taxRate, issuer, amount, "fw_player_kill", reference, cancellationToken);
            context.AfterCommit(_ =>
            {
                foreach (var change in credit.Changes) loyalty.AnnounceCommitted(change);
                return Task.CompletedTask;
            });
            // notificationTypeFacWarLPPayoutKill, groupWar and eventFacWarLPKillPayout.
            if (credit.MemberAmount > 0 && mailbox() is { } notifications)
                await notifications.WriteNotificationsAsync(issuer, 105, 8, [pilot], reference, new JsonObject
                {
                    ["locationID"] = kill.SolarSystemId, ["charRefID"] = victim.Id, ["corpID"] = issuer,
                    ["amount"] = credit.MemberAmount, ["event"] = 367, ["itemRefID"] = kill.ShipTypeId,
                }, cancellationToken, context);
        }
    }

    private async Task<long> WarFactionAtAsync(EventContext context, Character character, long atMs, CancellationToken cancellationToken)
    {
        if (character.DirectFactionId is > 0)
            return character.DirectFactionId.Value;
        if (FwFactions.FactionOfMilitiaCorporation(character.CorporationId) is > 0 and var militia)
            return militia;
        if (character.CorporationId <= 0)
            return 0;
        var corporationFaction = await store.FactionAtAsync(context.Connection, context.Transaction, FwStore.CorporationKind,
            character.CorporationId, atMs, cancellationToken);
        if (corporationFaction > 0)
            return corporationFaction;
        if (character.AllianceId is { } allianceId && allianceId > 0)
            return await store.FactionAtAsync(context.Connection, context.Transaction, FwStore.AllianceKind, allianceId, atMs, cancellationToken);
        return 0;
    }
}
