using System.Text.Json.Nodes;
using Eve.Characters;
using Eve.Corporations;
using Eve.Dogma;
using Eve.Events;
using Eve.Host.Persistence.Mail;
using Eve.Inventory;
using Eve.Services;
using Eve.Structures;
using static Eve.Host.Persistence.Billing.CharacterBillNotifications;

namespace Eve.Host.Persistence.Structures;

internal sealed class StructureLifecycleNotifications(
    PgCharacterStore characters, CorporationStore corporations, DogmaStatic dogma, PersistenceTransactionMailbox mailbox)
{
    public void Subscribe(EventBus events) => events.Subscribe("structure.lifecycle.inbox",
        [StructureTimers.StateChangedTopic, StructureTimers.ServiceModulesOfflinedTopic,
         PersistenceStructureAssetSafetyReadModel.WrappedTopic], DeliverAsync);

    internal static void SubscribeAbandonmentWarnings(EventBus events, PgItemStore items, PgCharacterStore characters,
        PersistenceTransactionMailbox mailbox) =>
        events.Subscribe("structure.abandonment_warning.inbox", [StructureTimers.AbandonmentWarningTopic], async (context, token) =>
        {
            var warning = context.Event.Payload<StructureAbandonmentWarning>()!;
            var assets = await items.InContainerAsync(context.Connection, context.Transaction, warning.StructureId, token);
            foreach (var owner in assets.Select(item => item.OwnerId).Where(id => id > 0).Distinct().Order())
            {
                var pilot = await characters.GetAsync(owner, token);
                if (pilot is { IsDeleted: true })
                    continue;
                var corporate = pilot is null;
                IEnumerable<long> recipients = corporate
                    ? (await characters.ForCorporationAsync(owner, token)).Select(member => member.Id)
                    : [owner];

                var data = BaseData(warning.StructureId, warning.TypeId, warning.SolarSystemId);
                data["isCorpOwned"] = corporate;
                data["daysUntilAbandon"] = warning.DaysRemaining;
                data["structureLink"] = $"<a href=\"showinfo:{warning.TypeId}//{warning.StructureId}\">{System.Net.WebUtility.HtmlEncode(warning.Name)}</a>";
                // V24 notifications/common/formatters/structures.py: StructureImpendingAbandonmentAssetsAtRisk.
                await mailbox.WriteNotificationsAsync(corporate ? owner : warning.OwnerCorporationId, 249, 7, recipients,
                    $"structure-abandonment:{warning.StructureId}:{warning.AbandonAtMs}:{owner}", data, token, context, emitLive: false);
            }
        });

    private async Task DeliverAsync(EventContext context, CancellationToken token)
    {
        if (context.Event.Topic == PersistenceStructureAssetSafetyReadModel.WrappedTopic)
        {
            var wrap = context.Event.Payload<PersistenceStructureAssetSafetyReadModel.AssetsWrapped>()!;
            var data = BaseData(wrap.StructureId, wrap.TypeId, wrap.SystemId);
            data["isCorpOwned"] = wrap.IsCorporation;
            data["assetSafetyDurationMinimum"] = FiletimeLong(5 * TimeSpan.TicksPerDay);
            data["assetSafetyDurationFull"] = FiletimeLong(20 * TimeSpan.TicksPerDay);
            data["assetSafetyMinimumTimestamp"] = FiletimeLong(Py.FileTimeFromUnixMs(wrap.CreatedMs) + 5 * TimeSpan.TicksPerDay);
            data["assetSafetyFullTimestamp"] = FiletimeLong(Py.FileTimeFromUnixMs(wrap.CreatedMs) + 20 * TimeSpan.TicksPerDay);
            data["validDeliverySystems"] = new JsonArray(wrap.DeliverySystems.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray());
            data["newStationID"] = wrap.StationId;
            data["structureLink"] = $"<a href=\"showinfo:{wrap.TypeId}//{wrap.StructureId}\">{System.Net.WebUtility.HtmlEncode(wrap.Name)}</a>";
            IEnumerable<long> recipients = wrap.IsCorporation
                ? (await characters.ForCorporationAsync(wrap.OwnerId, token)).Select(member => member.Id)
                : [wrap.OwnerId];
            await mailbox.WriteNotificationsAsync(wrap.SenderId, 190, 7, recipients,
                $"asset-safety:{wrap.WrapId}:moved", data, token, context, emitLive: false);
            return;
        }
        if (context.Event.Topic == StructureTimers.ServiceModulesOfflinedTopic)
        {
            var modules = context.Event.Payload<StructureServiceModulesOfflined>()!;
            if (modules.OwnerCorporationId <= 0 || modules.ModuleTypeIds is not { Length: > 0 } types) return;
            var data = BaseData(modules.StructureId, modules.TypeId, modules.SolarSystemId);
            data["listOfServiceModuleIDs"] = new JsonArray(types.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray());
            await WriteAsync(modules.OwnerCorporationId, 198, data, context, token);
            return;
        }

        var change = context.Event.Payload<StructureStateChanged>()!;
        if (change.OwnerCorporationId <= 0 || change.TypeId <= 0) return;
        foreach (var type in Types(change))
        {
            var data = StateData(change, type, context.Event.OccurredMs);
            if (type is 182 or 183 or 188)
            {
                var owner = await corporations.GetAsync(change.OwnerCorporationId, token);
                if (owner is null) continue;
                data["ownerCorpName"] = owner.Name;
                data["ownerCorpLinkData"] = new JsonArray("showinfo", 2, owner.Id);
            }
            if (type == 185 && change.State == StructureState.OnliningVulnerable)
            {
                await dogma.EnsureTypesAsync([change.TypeId], token);
                if (dogma.Type(change.TypeId)?.Attributes.TryGetValue(3101, out var core) == true && core > 0)
                    data["requiresDeedTypeID"] = checked((int)core);
            }
            await WriteAsync(change.OwnerCorporationId, type, data, context, token);
        }
    }

    private async Task WriteAsync(long owner, int type, JsonObject data, EventContext context, CancellationToken token)
    {
        var members = await characters.ForCorporationAsync(owner, token);
        await mailbox.WriteNotificationsAsync(owner, type, 7, members.Select(member => member.Id),
            $"structure:{context.Event.Id}:{type}", data, token, context, emitLive: false);
    }

    internal static IEnumerable<int> Types(StructureStateChanged change)
    {
        if (change.Removal is not null)
        {
            if (change.Removal == "destroyed") yield return 188;
            yield break;
        }
        if (change.PreviousUpkeep == UpkeepState.FullPower && change.Upkeep == UpkeepState.LowPower)
            yield return 207;
        if (change.PreviousUpkeep != UpkeepState.FullPower && change.Upkeep == UpkeepState.FullPower)
            yield return 208;
        if (change.PreviousUnanchorEndsMs == 0 && change.UnanchorEndsMs > 0)
            yield return 183;
        if (change.PreviousState == change.State) yield break;
        switch (change.PreviousState, change.State)
        {
            case (_, StructureState.Anchoring):
                yield return 182;
                break;
            case (StructureState.Anchoring, StructureState.OnliningVulnerable) when change.Timer.EndsMs == 0:
            case (StructureState.OnliningVulnerable, StructureState.ShieldVulnerable):
                yield return 185;
                break;
            case (StructureState.ShieldVulnerable, StructureState.ArmorReinforce or StructureState.HullReinforce):
                yield return 186;
                break;
            case (StructureState.ArmorVulnerable, StructureState.HullReinforce):
                yield return 187;
                break;
        }
    }

    internal static JsonObject BaseData(long id, int type, int system) => new()
    {
        ["structureID"] = id,
        ["structureShowInfoData"] = new JsonArray("showinfo", type, id),
        ["solarsystemID"] = system,
        ["structureTypeID"] = type,
    };

    internal static JsonObject StateData(StructureStateChanged change, int type, long occurredMs)
    {
        var data = BaseData(change.StructureId, change.TypeId, change.SolarSystemId);
        if (type is 182 or 183 or 186 or 187)
        {
            var end = type == 183 ? change.UnanchorEndsMs : change.Timer.EndsMs;
            data["timeLeft"] = FiletimeLong(Math.Max(0, end - occurredMs) * TimeSpan.TicksPerMillisecond);
            if (type is 186 or 187) data["timestamp"] = FiletimeLong(Py.FileTimeFromUnixMs(end));
            if (type != 183)
            {
                var repair = change.State == StructureState.HullReinforce ? StructureTimes.HullRepairMs : StructureTimes.RepairMs;
                data["vulnerableTime"] = FiletimeLong(repair * TimeSpan.TicksPerMillisecond);
            }
        }
        if (type == 188) data["isAbandoned"] = change.PreviousUpkeep == UpkeepState.Abandoned;
        return data;
    }
}
