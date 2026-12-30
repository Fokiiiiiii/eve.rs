using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Eve.Characters;
using Eve.Crimewatch;
using Eve.Events;
using Eve.GameStore;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Space;
using Eve.Ships;
using Npgsql;

namespace Eve.Host.Persistence.Killmails;

/// <summary>Persists a ship destruction and its kill report in the event transaction.</summary>
internal sealed class PersistenceShipKillmailRecorder(
    PersistenceStore store,
    OwnerSession owner,
    GameStoreCache cache,
    Eve.Host.Persistence.Mail.PersistenceTransactionMailbox mailbox,
    PgCharacterStore characters,
    PersistenceShipKillMarks killMarks,
    PgCrimewatchStore crimewatch,
    Eve.Relations.RelationStore relations,
    Func<IReadOnlyList<long>, CancellationToken, Task<IReadOnlyDictionary<long, decimal>>> readBasePrices,
    Func<long, CancellationToken, Task<double>> readSecurityStatus,
    Eve.Services.Crimewatch.PlayerBountyKills playerBountyKills,
    Func<long, CancellationToken, Task<IReadOnlyList<long>>> readFleetSharers,
    Func<NpgsqlConnection, NpgsqlTransaction, string, CancellationToken, Task> schedulePlayerBountyPayout,
    Action<long, JsonObject> recordMapKill,
    Action<long, string, string, PyValue[]> sendNotification,
    Action<long, int> displayKillMarks)
{
    public const string SubscriberName = "killmail.ship-destruction";
    private const string Table = "killmails";
    private const long ConcordCorporationId = 1_000_125;

    public void Subscribe(EventBus events) =>
        events.Subscribe(SubscriberName, [ShipKillmailEvent.Topic], RecordAsync);

    private async Task RecordAsync(EventContext context, CancellationToken cancellationToken)
    {
        var occurred = context.Event.Payload<ShipKillmailEvent>()
            ?? throw new InvalidOperationException("The ship killmail event has no payload.");
        if (occurred.CharacterId is < 0 || occurred.ShipId <= 0 || occurred.ShipTypeId <= 0 ||
            occurred.SolarSystemId <= 0 || occurred.OccurredAtMs <= 0)
            throw new InvalidOperationException("The ship killmail event is missing required victim data.");

        await using (var command = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended('eve-host.killmail.next-id', 0))",
            context.Connection, context.Transaction))
            await command.ExecuteScalarAsync(cancellationToken);

        var metadataJson = await store.ReadRowAsync(context.Connection, context.Transaction, Table, "_meta", cancellationToken);
        var metadata = metadataJson is null ? new JsonObject() :
            JsonNode.Parse(metadataJson) as JsonObject ?? throw new InvalidOperationException("The killmail metadata row is not an object.");
        var killId = PositiveLong(metadata["nextKillID"], 1);
        metadata["version"] ??= 1;
        metadata["nextKillID"] = checked(killId + 1);

        var attackerCharacterIds = occurred.Attackers
            .Where(attacker => attacker.CharacterId is > 0)
            .Select(attacker => attacker.CharacterId!.Value)
            .Distinct()
            .ToArray();
        var attackerCharacters = attackerCharacterIds.Length == 0
            ? new Dictionary<long, Character>()
            : (await characters.GetManyAsync(attackerCharacterIds, cancellationToken)).ToDictionary(character => character.Id);
        var basePriceTypeIds = new HashSet<long> { occurred.ShipTypeId };
        AddItemTypes(occurred.Items, basePriceTypeIds);
        var prices = await readBasePrices([.. basePriceTypeIds], cancellationToken);
        var killTime = Py.FileTimeFromUnixMs(occurred.OccurredAtMs);

        JsonObject AttackerRecord(ShipKillmailAttacker attacker, int damageDone)
        {
            attackerCharacters.TryGetValue(attacker.CharacterId ?? 0, out var character);
            return new JsonObject
            {
                ["characterID"] = Positive(character is null ? 0 : attacker.CharacterId ?? 0),
                ["corporationID"] = Positive(attacker.CorporationId > 0 ? attacker.CorporationId : character?.CorporationId ?? 0),
                ["allianceID"] = Positive(attacker.AllianceId > 0 ? attacker.AllianceId : character?.AllianceId ?? 0),
                ["factionID"] = Positive(attacker.FactionId > 0 ? attacker.FactionId : character?.FactionId ?? 0),
                ["shipTypeID"] = Positive(attacker.ShipTypeId),
                ["weaponTypeID"] = Positive(attacker.WeaponTypeId),
                ["damageDone"] = damageDone,
                ["securityStatus"] = attacker.SecurityStatus is { } status ? JsonValue.Create(status) : null,
            };
        }

        var (finalInput, otherAttackers) = SummarizeAttackers(occurred);
        var finalCharacter = finalInput?.CharacterId is { } finalCharacterId && finalCharacterId > 0
            ? attackerCharacters.GetValueOrDefault(finalCharacterId)
            : null;
        var updatedMarks = await killMarks.RecordAsync(context.Connection, context.Transaction, occurred,
            finalCharacter is null ? null : finalInput, cancellationToken);
        var bountyClaimed = occurred.BountyClaimed;
        if (bountyClaimed is null && occurred.CharacterId is > 0 && finalCharacter is { } hunter && finalInput is not null)
        {
            // Older unsatisfied events have no reservation. The contribution cutoff protects later placements.
            var sharers = occurred.BountySharers ?? await readFleetSharers(hunter.Id, cancellationToken);
            bountyClaimed = await ClaimBountyAsync(playerBountyKills, context.Connection, context.Transaction,
                occurred, finalInput, prices, sharers, schedulePlayerBountyPayout, cancellationToken);
        }
        var finalCorp = finalInput is null ? 0 : finalInput.CorporationId > 0 ? finalInput.CorporationId : finalCharacter?.CorporationId ?? 0;
        var finalAlliance = finalInput is null ? 0 : finalInput.AllianceId > 0 ? finalInput.AllianceId : finalCharacter?.AllianceId ?? 0;
        var finalFaction = finalInput is null ? 0 : finalInput.FactionId > 0 ? finalInput.FactionId : finalCharacter?.FactionId ?? 0;
        double? finalSecurityStatus = finalInput?.SecurityStatus;
        if (finalSecurityStatus is null && finalCharacter is not null)
            finalSecurityStatus = await readSecurityStatus(finalCharacter.Id, cancellationToken);

        var killRight = occurred.CharacterId is > 0
            ? await crimewatch.ConsumeKillRightAfterKillAsync(
                occurred.CharacterId.Value, finalInput?.CharacterId ?? 0, occurred.ShipId,
                occurred.OccurredAtMs, cancellationToken)
            : null;

        var damage = RoundDamage(occurred.DamageTaken, finalInput?.DamageDone ?? 0, otherAttackers);
        var attackRecords = new JsonArray();
        for (var i = 0; i < otherAttackers.Count; i++)
        {
            var attacker = otherAttackers[i];
            var record = AttackerRecord(attacker, damage.Attackers[i]);
            if (record["securityStatus"] is null && attacker.CharacterId is { } characterId &&
                attackerCharacters.ContainsKey(characterId))
                record["securityStatus"] = await readSecurityStatus(characterId, cancellationToken);
            attackRecords.Add(record);
        }

        var itemRecords = new JsonArray();
        foreach (var item in occurred.Items)
            itemRecords.Add(ItemRecord(item));

        var itemLost = ItemValue(occurred.Items, prices, destroyedOnly: false);
        var itemDestroyed = ItemValue(occurred.Items, prices, destroyedOnly: true);
        var shipPrice = prices.GetValueOrDefault(occurred.ShipTypeId);
        var war = finalInput is null || occurred.SelfDestructed ? null : await WarReportReadModel.FindWarAsync(relations,
            new[] { finalCorp, finalAlliance }.Where(id => id > 0).ToArray(),
            new[] { occurred.CorporationId, occurred.AllianceId }.Where(id => id > 0).ToArray(),
            occurred.OccurredAtMs, cancellationToken);
        var recordObject = new JsonObject
        {
            ["killID"] = killId,
            ["killmailID"] = killId,
            ["killTime"] = killTime,
            ["killmailTime"] = occurred.OccurredAtMs,
            ["solarSystemID"] = occurred.SolarSystemId,
            ["moonID"] = null,
            ["victimCharacterID"] = Positive(occurred.CharacterId ?? 0),
            ["victimCorporationID"] = Positive(occurred.CorporationId),
            ["victimAllianceID"] = Positive(occurred.AllianceId),
            ["victimFactionID"] = Positive(occurred.FactionId),
            ["victimShipTypeID"] = occurred.ShipTypeId,
            ["victimDamageTaken"] = damage.Total,
            ["finalCharacterID"] = Positive(finalCharacter?.Id ?? 0),
            ["finalCorporationID"] = Positive(finalCorp),
            ["finalAllianceID"] = Positive(finalAlliance),
            ["finalFactionID"] = Positive(finalFaction),
            ["finalShipTypeID"] = Positive(finalInput?.ShipTypeId ?? 0),
            ["finalWeaponTypeID"] = Positive(finalInput?.WeaponTypeId ?? 0),
            ["finalSecurityStatus"] = finalSecurityStatus,
            ["finalDamageDone"] = damage.Final,
            ["warID"] = war is { } activeWar ? JsonValue.Create(activeWar.Id) : null,
            ["warVictimSide"] = war?.VictimSide,
            ["iskLost"] = Math.Max(0, shipPrice + itemLost),
            ["iskDestroyed"] = Math.Max(0, shipPrice + itemDestroyed),
            ["bountyClaimed"] = bountyClaimed is > 0 ? bountyClaimed : null,
            ["loyaltyPoints"] = null,
            ["killRightSupplied"] = Positive(killRight?.OwnerCharacterId ?? 0),
            ["attackers"] = attackRecords,
            ["items"] = itemRecords,
        };
        if (occurred.SelfDestructed)
            recordObject["selfDestructed"] = true;
        recordObject["killBlob"] = BuildKillBlob(recordObject);

        var recordKey = RowCodec.Explode(Table, new JsonObject
        {
            ["records"] = new JsonObject { [Key(killId)] = recordObject },
        }).Keys.Single(key => key != "records");
        var recordUpserts = new[]
        {
            new RowUpsert("_meta", metadata.ToJsonString()),
            new RowUpsert(recordKey, recordObject.ToJsonString()),
        };
        owner.AssertHealthy();
        await store.ApplyChangesAsync(context.Connection, context.Transaction, Table, recordUpserts, [], owner.Fence, cancellationToken);

        var killmailHash = KillmailHash(recordObject);
        var notificationData = new JsonObject
        {
            ["killMailHash"] = killmailHash,
            ["killMailID"] = killId,
            ["victimShipTypeID"] = occurred.ShipTypeId,
        };
        context.AfterCommit(_ =>
        {
            if (updatedMarks is { } count)
                displayKillMarks(finalInput!.SourceShipId, count);
            recordMapKill(killId, recordObject);
            var metadataResult = cache.Write(Table, "/_meta", metadata);
            if (!metadataResult.Success)
                throw new InvalidOperationException("The committed killmail metadata could not update the GameStore cache.");
            var cacheResult = cache.Write(Table, $"/records/{Key(killId)}", recordObject);
            if (!cacheResult.Success)
                throw new InvalidOperationException("The committed killmail could not update the GameStore cache.");
            return Task.CompletedTask;
        });
        if (occurred.CharacterId is { } victimCharacterId && victimCharacterId > 0)
        {
            if (bountyClaimed is > 0)
                await mailbox.WriteNotificationsAsync(ConcordCorporationId, 111, 10, [victimCharacterId],
                    $"bounty-claimed:{killId}", new JsonObject
                    {
                        ["victimID"] = victimCharacterId, ["bounty"] = (double)bountyClaimed.Value,
                    }, cancellationToken, context, killTime);
            await mailbox.WriteNotificationsAsync(ConcordCorporationId, 140, 8, [victimCharacterId],
                $"killmail:{killId}", notificationData, cancellationToken, context, killTime);
            context.AfterCommit(_ =>
            {
                sendNotification(victimCharacterId, "OnKillNotification", "charid", []);
                sendNotification(victimCharacterId, "OnShipDeath", "charid", []);
                return Task.CompletedTask;
            });

        }
        var finalBlowCharacterId = finalCharacter?.Id ?? 0;
        // an NPC's death is kept for the map alone: only a pilot's or a player corporation's loss is a kill report (the rule of the killmail history)
        var playerLoss = occurred.CharacterId is > 0 || occurred.CorporationId >= 2_000_000;
        if (playerLoss && finalBlowCharacterId > 0 && finalBlowCharacterId != occurred.CharacterId)
        {
            var finalBlowData = (JsonObject)notificationData.DeepClone();
            finalBlowData["victimID"] = Positive(occurred.CharacterId ?? 0);
            await mailbox.WriteNotificationsAsync(ConcordCorporationId, 141, 8, [finalBlowCharacterId],
                $"killmail:finalblow:{killId}", finalBlowData, cancellationToken, context, killTime);
            context.AfterCommit(_ =>
            {
                sendNotification(finalBlowCharacterId, "OnKillNotification", "charid", []);
                return Task.CompletedTask;
            });
        }
    }

    internal static (ShipKillmailAttacker? Final, IReadOnlyList<ShipKillmailAttacker> Others) SummarizeAttackers(
        ShipKillmailEvent occurred)
    {
        var final = occurred.KillerShipId > 0
            ? occurred.Attackers.Where(attacker => attacker.SourceShipId == occurred.KillerShipId)
                .MaxBy(attacker => attacker.LastHitOrder)
            : null;
        if (final is null && occurred.SelfDestructed)
        {
            final = new ShipKillmailAttacker(null, occurred.CorporationId, occurred.AllianceId, occurred.FactionId,
                occurred.ShipId, occurred.ShipTypeId, 0, 0, null, 0);
        }

        var others = new List<ShipKillmailAttacker>();
        foreach (var group in occurred.Attackers.GroupBy(attacker => attacker.CharacterId))
        {
            if (group.Key is not > 0)
            {
                others.AddRange(group.Where(attacker => !ReferenceEquals(attacker, final)));
                continue;
            }

            var total = group.Sum(attacker => attacker.DamageDone);
            if (group.Key == final?.CharacterId)
                final = final with { DamageDone = total };
            else
                others.Add(group.MaxBy(attacker => attacker.DamageDone)! with { DamageDone = total });
        }
        return (final, [.. others.OrderByDescending(attacker => attacker.DamageDone)]);
    }

    internal static (int Total, int Final, int[] Attackers) RoundDamage(
        double total, double final, IReadOnlyList<ShipKillmailAttacker> attackers)
    {
        static double Bounded(double damage) => double.IsFinite(damage) ? Math.Clamp(damage, 0, int.MaxValue) : 0;

        var values = new double[attackers.Count + 1];
        values[0] = Bounded(final);
        for (var i = 0; i < attackers.Count; i++)
            values[i + 1] = Bounded(attackers[i].DamageDone);
        var whole = Array.ConvertAll(values, value => (int)value);
        var totalPoints = KillmailDamage.WirePoints(total);
        // Leave untracked damage unattributed. Distribute only the whole points represented in the ledger.
        var pointsToDistribute = Math.Min(totalPoints, (long)values.Sum()) - whole.Sum(value => (long)value);
        if (pointsToDistribute > 0)
        {
            foreach (var index in Enumerable.Range(0, values.Length)
                .OrderByDescending(index => values[index] - whole[index]).Take((int)pointsToDistribute))
                whole[index]++;
        }
        return (totalPoints, whole[0], whole[1..]);
    }

    internal static Task<decimal?> ClaimBountyAsync(Eve.Services.Crimewatch.PlayerBountyKills bounties,
        NpgsqlConnection connection, NpgsqlTransaction transaction, ShipKillmailEvent loss, ShipKillmailAttacker hunter,
        IReadOnlyDictionary<long, decimal> prices, IReadOnlyList<long>? sharers,
        Func<NpgsqlConnection, NpgsqlTransaction, string, CancellationToken, Task> schedule, CancellationToken token) =>
        bounties.ClaimShipLossInTransactionAsync(connection, transaction,
            (loss.CharacterId ?? 0, loss.CorporationId, loss.AllianceId), loss.ShipId, loss.ShipTypeId,
            KillmailContents(loss.Items).ToArray(), (hunter.CharacterId ?? 0, hunter.CorporationId, hunter.AllianceId),
            loss.OccurredAtMs, prices, (conn, tx, payoutId) => schedule(conn, tx, payoutId, token), sharers, token);

    internal static void AddItemTypes(IEnumerable<ShipDeathItem> items, ISet<long> typeIds)
    {
        foreach (var item in items)
        {
            if (item.TypeId > 0)
                typeIds.Add(item.TypeId);
            AddItemTypes(item.Contents, typeIds);
        }
    }

    private static IEnumerable<(int TypeId, long Quantity)> KillmailContents(IEnumerable<ShipDeathItem> items)
    {
        foreach (var item in items)
        {
            yield return (item.TypeId, checked(item.QuantityDropped + item.QuantityDestroyed));
            foreach (var child in KillmailContents(item.Contents))
                yield return child;
        }
    }

    internal static JsonObject ItemRecord(ShipDeathItem item)
    {
        var contents = new JsonArray();
        foreach (var child in item.Contents)
            contents.Add(ItemRecord(child));
        return new JsonObject
        {
            ["typeID"] = item.TypeId,
            ["flag"] = item.Flag,
            ["singleton"] = item.BlueprintCopy ? 2 : item.Singleton ? 1 : 0,
            ["qtyDropped"] = item.QuantityDropped,
            ["qtyDestroyed"] = item.QuantityDestroyed,
            ["contents"] = contents,
        };
    }

    private static decimal ItemValue(IEnumerable<ShipDeathItem> items, IReadOnlyDictionary<long, decimal> prices, bool destroyedOnly) =>
        items.Sum(item => prices.GetValueOrDefault(item.TypeId) *
            (destroyedOnly ? item.QuantityDestroyed : item.QuantityDropped + item.QuantityDestroyed) +
            ItemValue(item.Contents, prices, destroyedOnly));

    internal static string BuildKillBlob(JsonObject record)
    {
        var attackers = record["attackers"] as JsonArray ?? [];
        var items = record["items"] as JsonArray ?? [];
        var xml = new StringBuilder("<attackers>");
        foreach (var attacker in attackers.OfType<JsonObject>())
        {
            xml.Append("<a");
            XmlAttribute(xml, "c", attacker["characterID"]);
            XmlAttribute(xml, "r", attacker["corporationID"]);
            XmlAttribute(xml, "a", attacker["allianceID"]);
            XmlAttribute(xml, "f", attacker["factionID"]);
            XmlAttribute(xml, "s", attacker["shipTypeID"]);
            XmlAttribute(xml, "w", attacker["weaponTypeID"]);
            XmlAttribute(xml, "d", JsonValue.Create(Math.Truncate(Number(attacker["damageDone"]))));
            xml.Append(" t=\"").Append(XmlEscape(attacker["securityStatus"] is null ? "0.0" :
                Number(attacker["securityStatus"]).ToString("0.0", CultureInfo.InvariantCulture))).Append("\" />");
        }
        xml.Append("</attackers><items>");
        foreach (var item in items.OfType<JsonObject>())
            AppendContainerXml(xml, item);
        return xml.Append("</items>").ToString();
    }

    private static void AppendContainerXml(StringBuilder xml, JsonObject item)
    {
        var dropped = Number(item["qtyDropped"]) > 0;
        List<JsonObject>? displaced = null;
        StartItemXml(xml, item, item["qtyDropped"], item["qtyDestroyed"]);
        if (item["contents"] is JsonArray children)
        {
            foreach (var child in children.OfType<JsonObject>())
            {
                var matching = child[dropped ? "qtyDropped" : "qtyDestroyed"];
                if (Number(matching) > 0)
                {
                    StartItemXml(xml, child, dropped ? matching : null, dropped ? null : matching);
                    xml.Append("</i>");
                }
                if (Number(child[dropped ? "qtyDestroyed" : "qtyDropped"]) > 0)
                    (displaced ??= []).Add(child);
            }
        }
        xml.Append("</i>");

        // CombatLog_CopyText files a child under its parent's disposition. Emit the other portion at the top level.
        if (displaced is null)
            return;
        foreach (var child in displaced)
        {
            StartItemXml(xml, child, dropped ? null : child["qtyDropped"], dropped ? child["qtyDestroyed"] : null);
            xml.Append("</i>");
        }
    }

    private static void StartItemXml(StringBuilder xml, JsonObject item, JsonNode? dropped, JsonNode? destroyed)
    {
        xml.Append("<i");
        XmlAttribute(xml, "t", item["typeID"]);
        XmlAttribute(xml, "f", item["flag"]);
        XmlAttribute(xml, "s", item["singleton"]);
        XmlAttribute(xml, "d", dropped);
        XmlAttribute(xml, "x", destroyed);
        xml.Append('>');
    }

    private static void XmlAttribute(StringBuilder xml, string name, JsonNode? value)
    {
        if (value is null)
            return;
        xml.Append(' ').Append(name).Append("=\"").Append(XmlEscape(value.ToString())).Append('"');
    }

    private static string XmlEscape(string value) => value.Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("\"", "&quot;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal);

    private static double Number(JsonNode? value) =>
        double.TryParse(value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var result) && double.IsFinite(result)
            ? result
            : 0;

    private static string KillmailHash(JsonObject record)
    {
        var text = string.Concat(PythonString(record["victimCharacterID"]), PythonString(record["finalCharacterID"]),
            PythonString(record["victimShipTypeID"]), PythonString(record["killTime"]));
        return Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    }

    private static string PythonString(JsonNode? value) => value?.ToString() ?? "None";

    private static JsonNode? Positive(long value) => value > 0 ? JsonValue.Create(value) : null;

    private static long PositiveLong(JsonNode? value, long fallback) =>
        long.TryParse(value?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : fallback;

    private static string Key(long value) => value.ToString(CultureInfo.InvariantCulture);
}
