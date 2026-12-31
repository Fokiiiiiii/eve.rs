using System.Net;
using System.Net.Sockets;
using Eve.Characters;
using Eve.Data;
using Eve.Host;
using Eve.Identity;
using Eve.Dogma;
using Eve.Fitting;
using Eve.GameStore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Eve.Inventory;
using Eve.Ships;
using Eve.Marshal;
using Eve.Npc;
using Eve.Sde;
using Eve.Skills;
using Eve.Universe;
using Eve.Wallet;
using Npgsql;
using Sentry;
using Eve.Services;
using Eve.Services.CharacterSelect;
using Eve.Services.Core;
using Eve.Services.Dogma;
using Eve.Services.Inventory;
using Eve.Services.CharacterInfo;
using Eve.Services.Skills;
using Eve.Services.Slash;
using Eve.Services.Space;
using Eve.Space;
using Eve.Services.Station;
using Eve.Services.Wallet;
using static Eve.Host.HostConfiguration;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    /// <summary>Corporations: management, registry, standings, wars and votes.</summary>
    private IReadOnlyList<IService> CorporationRpc()
    {
        if (spaceSessions is not null)
            spaceSessions.ApplyPendingCorporationRemoval = corporationLogin.AfterDockingAsync;
        Eve.Services.Corporations.CorporationShareNotifications.Register(corporations, characters, characterSessions, foundations.Events);
        var mutualWarInvites = new Eve.Services.Corporations.MutualWarInviteRuntimeState(
            source, foundations.Relations, characterSessions, now, CanManageWarAsync);
        var standingMgr = new Eve.Services.Corporations.StandingMgrService(foundations.Reads, corporations, now);
        standingMgr.RegisterCorporationStandingNotifications(foundations.Events, foundations.Relations, characterSessions);
        return
        [
            new Eve.Services.Corporations.CorpMgrService(
                corporations, characters, items, itemTypes, corporationOfficeStore,
                resolveAssetLocation: id => stations.Get(id) is { } station
                    ? (station.SolarSystemId, (int?)station.TypeId)
                    : id is >= 0 and <= int.MaxValue && solarSystems.Get((int)id) is { } system
                        ? ((long)system.Id, (int?)null)
                        : null,
                readAssetWraps: structureAssetSafetyReadModel.ReadStoredCorporationAssetWrapsAsync,
                npcCharacterCorporations: npcCharacterCorporations, readWarEligibility: ReadWarEligibilityAsync),
            new Eve.Services.Corporations.MutualWarInviteMgrService(
                mutualWarInvites.ReadPendingInvitesAsync,
                mutualWarInvites.ReadInvitesBlockedAsync,
                mutualWarInvites.SendInviteByPlayerAsync,
                mutualWarInvites.WithdrawInviteByPlayerAsync,
                mutualWarInvites.RespondToInviteByPlayerAsync,
                mutualWarInvites.SetInvitesBlockedByPlayerAsync),
            new Eve.Services.Corporations.CorporationService(corporations, characters, characterSessions,
                readWarEligibility: ReadWarEligibilityAsync, readNpcMarketActivity: ReadNpcCorporationMarketActivityAsync),
            new Eve.Services.Corporations.CorpRegistryService(corporations, characters, now, characterSessions, items,
                  readRecentCorporationKillmails: ReadRecentCorporationKillmailPageAsync,
                  readCharacterAllyBaseCost: ReadCharacterAllyBaseCostAsync,
                  declareWar: CreateWarDeclarationAsync,
                  validateWarHQ: (call, ownerId, structureId, token) =>
                      structureDirectoryReadModel.IsValidWarHQAsync(call, ownerId, structureId, token),
                  readWarEligibility: ReadWarEligibilityAsync,
                  readWarFaction: WarFactionSessionOfAsync)
            {
                AllianceAffiliationWriter = allianceDue.WriteAffiliationAsync,
                FriendlyFireTimerStartedAsync = WriteFriendlyFireTimerAsync
            },
            new Eve.Services.Corporations.CorpRecruitmentProxyService(corporations, characters, now, characterSessions),
            officeManager,
            standingMgr,
            CharacterWarsInfo,
            new Eve.Services.Corporations.VoteManagerService(corporations, characterSessions, characters, corporationLogin),
            new Eve.Services.Corporations.ItemLockingService(corporations),
            new Eve.Services.Corporations.CorpStationMgrService(corporations, characterSessions, StandingTowardAsync, StationPlace,
                StationStandingRulesAsync, now),
            new Eve.Services.Corporations.WarRegistryService(
                source, foundations.Relations,
                new Eve.Corporations.WarNegotiationStore(source, corporationSchema), economyWallets,
                characterSessions, now, CanManageWarAsync,
                ResolveWarWalletOwnerAsync, ReadCharacterAllyBaseCostAsync,
                (owners, sender, type, data, key, token) => NotifyWarOwnersAsync(owners, sender, type, data, key, token, null),
                async (ownerId, token) => await corporations.AllianceAsync(ownerId, token) is { Deleted: false },
                staffAudit: new Eve.Host.Persistence.StaffAuditStore(source, accounts.Schema).RunAsync)
            {
                DescribePaymentAsync = async (ownerId, corporationId, accountKey, token) =>
                {
                    var corporation = await corporations.GetAsync(corporationId, token);
                    var name = ownerId == corporationId ? corporation?.Name : (await corporations.AllianceAsync(ownerId, token))?.Name;
                    var division = corporation?.Settings.TryGetProperty("divisionNames", out var names) == true &&
                        names.TryGetProperty((accountKey - 992).ToString(System.Globalization.CultureInfo.InvariantCulture), out var label)
                        ? label.GetString() : null;
                    return (name ?? ownerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        string.IsNullOrEmpty(division) ? "Master Wallet" : division);
                },
            },
        ];
    }

    private async ValueTask<long?> ResolveWarWalletOwnerAsync(long ownerId, CancellationToken token)
    {
        if (await corporations.GetAsync(ownerId, token) is { Deleted: false }) return ownerId;
        if (await corporations.AllianceAsync(ownerId, token) is { Deleted: false, ActiveExecutorId: > 0 } alliance)
            return alliance.ActiveExecutorId;
        return null;
    }

    private async Task NotifyWarOwnersAsync(IReadOnlyList<long> ownerIds, long senderId, int typeId,
        JsonObject data, string idempotencyKey, CancellationToken token, Eve.Events.EventContext? context)
    {
        var recipientCorporations = new SortedSet<long>();
        foreach (var ownerId in ownerIds.Distinct())
        {
            if (await corporations.GetAsync(ownerId, token) is { Deleted: false, IsNpc: false })
            {
                recipientCorporations.Add(ownerId);
                continue;
            }
            if (await corporations.AllianceAsync(ownerId, token) is { Deleted: false })
            {
                foreach (var member in await corporations.AllianceMembersAsync(ownerId, token))
                    recipientCorporations.Add(member.CorporationId);
            }
        }

        var recipients = new SortedSet<long>();
        if (recipientCorporations.Count == 0) return;
        if (context is not null)
        {
            foreach (var corporationId in recipientCorporations)
                recipients.UnionWith(await corporations.ActiveMemberCharacterIdsAsync(context.Connection, context.Transaction, corporationId, token));
        }
        else
        {
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            foreach (var corporationId in recipientCorporations)
                recipients.UnionWith(await corporations.ActiveMemberCharacterIdsAsync(connection, transaction, corporationId, token));
            await transaction.CommitAsync(token);
        }

        await notificationMailbox!.WriteNotificationsAsync(senderId, typeId, 8, recipients, idempotencyKey, data, token, context);
    }

    private async Task<bool> CanManageWarAsync(long characterId, long ownerId, CancellationToken token)
    {
        var member = await corporations.MemberAsync(characterId, token);
        if (member is null) return false;
        var corporation = await corporations.GetAsync(member.CorporationId, token);
        if (corporation is null || member.CorporationId <= 0) return false;

        if (ownerId != corporation.Id)
        {
            var alliance = await corporations.AllianceAsync(ownerId, token);
            if (alliance is not { Deleted: false } || alliance.ActiveExecutorId != corporation.Id ||
                corporation.AllianceId != ownerId)
                return false;
        }

        var isCeo = !corporation.CeoRolesSuspended && corporation.CeoId == characterId;
        var titles = await corporations.TitlesAsync(corporation.Id, token);
        var isDirector = (Eve.Corporations.CorporationRoles.Session(corporation, member, null, titles).AtAll &
            Eve.Corporations.CorporationRoles.Director) != 0;
        return isCeo || isDirector;
    }

    private async ValueTask<Eve.Services.Corporations.CorpWarDeclarationResult> CreateWarDeclarationAsync(
        Eve.Services.Corporations.CorpWarDeclarationRequest request, CancellationToken cancellationToken)
    {
        var created = await corporations.CreateWarDeclarationWithOutcomeAsync(
            request.CorporationId, request.DeclaredByCharacterId, request.AgainstId, request.WarHQId,
            request.TimeDeclaredFiletime, request.TimeStartedFiletime, request.DueFiletime, request.BillTypeId,
            request.BillAmount, request.CreditorId, request.OperationKey,
            async (connection, transaction, billId, token) =>
            {
                var attacker = await corporations.GetForUpdateAsync(connection, transaction, request.CorporationId, token);
                var target = await corporations.GetForUpdateAsync(connection, transaction, request.AgainstId, token);
                if (attacker?.AllianceId is not null || target?.AllianceId is not null)
                    throw Eve.Services.MachoErrors.ThrowUserError("CustomNotify", ("notify", new Eve.Marshal.PyStr("Wars involving an alliance member must be declared by and against the alliance.")));
                var eligibility = await ReadWarEligibilityBatchAsync([request.CorporationId, request.AgainstId], token);
                if (!eligibility.GetValueOrDefault(request.CorporationId) || !eligibility.GetValueOrDefault(request.AgainstId))
                    throw Eve.Services.MachoErrors.ThrowUserError("CustomNotify", ("notify", new Eve.Marshal.PyStr("Both sides must be eligible for war.")));
                await Eve.Services.Corporations.WarRegistryService.ValidateDeclarationAsync(
                    foundations.Relations, corporations.WarNegotiations, connection, transaction,
                    request.CorporationId, request.AgainstId, request.TimeDeclaredFiletime, token);
                var attrs = new
                {
                    declaredByCharacterID = request.DeclaredByCharacterId,
                    timeDeclared = request.TimeDeclaredFiletime.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    timeStarted = request.TimeStartedFiletime.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    timeFinished = (string?)null,
                    retracted = (string?)null,
                    retractedBy = (long?)null,
                    billID = billId,
                    mutual = 0,
                    fightingLegalNotified = 0,
                    openForAllies = 0,
                    createdFromWarID = (long?)null,
                    warHQID = request.WarHQId,
                    warHQ = request.WarHQId,
                    reasonEnded = 0,
                    reasonStarted = 0,
                    reward = 0
                };
                var change = await foundations.Relations.SetAsync(connection, transaction, "war",
                    request.CorporationId, request.AgainstId, 1.0, "declared", attrs, cancellationToken: token);
                if (change is not null)
                    return change.RelationId;
                return (await foundations.Relations.GetAsync("war", request.CorporationId, request.AgainstId,
                    connection, transaction, token, forUpdate: true))?.Id ?? 0;
            },
            cancellationToken);
        return new Eve.Services.Corporations.CorpWarDeclarationResult(created.WarId, created.BillId, created.DueFiletime, created.Replayed);
    }
}
