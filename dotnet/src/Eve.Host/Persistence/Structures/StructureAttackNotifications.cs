using System.Text.Json.Nodes;
using Eve.Characters;
using Eve.Events;
using Eve.Host.Persistence.Mail;
using Eve.Structures;

namespace Eve.Host.Persistence.Structures;

internal sealed class StructureAttackNotifications(
    PgCharacterStore characters,
    Func<long, CancellationToken, Task<string?>> corporationName,
    Func<long, CancellationToken, Task<string?>> allianceName,
    PersistenceTransactionMailbox mailbox)
{
    public void Subscribe(EventBus events) => events.Subscribe(
        "structure.under_attack.notifications",
        [StructureTimers.UnderAttackTopic],
        async (context, cancellationToken) =>
        {
            var attack = context.Event.Payload<StructureUnderAttack>()!;
            var hit = attack.Hit;
            if (await characters.GetAsync(hit.AggressorId, cancellationToken) is not { CorporationId: > 0 } aggressor
                || await corporationName(aggressor.CorporationId, cancellationToken) is not { Length: > 0 } corpName)
                return;

            var data = new JsonObject
            {
                ["structureID"] = attack.StructureId,
                ["structureShowInfoData"] = ShowInfo(attack.TypeId, attack.StructureId),
                ["solarsystemID"] = attack.SolarSystemId,
                ["structureTypeID"] = attack.TypeId,
                ["shieldPercentage"] = hit.Shield * 100,
                ["armorPercentage"] = hit.Armor * 100,
                ["hullPercentage"] = hit.Hull * 100,
                ["charID"] = hit.AggressorId,
                ["corpName"] = corpName,
                ["corpLinkData"] = ShowInfo(2, aggressor.CorporationId),
                ["allianceID"] = null,
            };
            if (aggressor.AllianceId is long allianceId && allianceId > 0
                && await allianceName(allianceId, cancellationToken) is { Length: > 0 } name)
            {
                data["allianceID"] = allianceId;
                data["allianceName"] = name;
                data["allianceLinkData"] = ShowInfo(16_159, allianceId);
            }

            var recipients = (await characters.ForCorporationAsync(attack.OwnerCorporationId, cancellationToken))
                .Select(character => character.Id);
            var key = attack.RepairStartedMs > 0
                ? $"structure-attack:{attack.StructureId}:{attack.State}:{attack.RepairStartedMs}"
                : $"structure-attack-event:{context.Event.Id}";
            await mailbox.WriteNotificationsAsync(attack.OwnerCorporationId, 184, 7, recipients, key, data,
                cancellationToken, context, emitLive: false);
        });

    private static JsonArray ShowInfo(int typeId, long itemId) =>
        new(JsonValue.Create("showinfo"), JsonValue.Create(typeId), JsonValue.Create(itemId));
}
