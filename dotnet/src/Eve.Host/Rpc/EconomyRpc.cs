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
    /// <summary>Account and market proxy.</summary>
    private IReadOnlyList<IService> EconomyRpc() =>
    [
            new AccountService(wallets, corporations, economyWallets)
            {
                ReadContactCost = ReadContactCostAsync,
                WriteContactCost = WriteContactCostAsync,
            },
            new Eve.Services.Market.MarketProxyService(market, marketTrading, marketTopology, characters, corporations, economyWallets,
                marketCatalog, now, marketExpiry, items, itemTypes, characterSessions,
                marketInventoryBroker.NotifyCorporationHangarObserversAsync),
    ];

    private ValueTask<int?> ReadContactCostAsync(long characterId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var read = mailCache.Read("characters", $"/{characterId}/characterSettings/cspaCharge");
        if (!read.Success)
        {
            if (read.ErrorMsg == "ENTRY_NOT_FOUND")
                return ValueTask.FromResult<int?>(0);
            throw new InvalidOperationException($"Could not read character CSPA charge: {read.ErrorMsg}.");
        }
        if (read.Data is null)
            return ValueTask.FromResult<int?>(null);
        if (read.Data is not JsonValue json || !json.TryGetValue<int>(out var cost) || cost is < 0 or > 1_000_000)
            throw new InvalidOperationException("The persisted character CSPA charge is invalid.");
        return ValueTask.FromResult<int?>(cost);
    }

    private ValueTask WriteContactCostAsync(long characterId, int? cost, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var write = mailCache.Write("characters", $"/{characterId}/characterSettings/cspaCharge",
            cost is { } amount ? JsonValue.Create(amount) : null);
        if (!write.Success)
            throw new InvalidOperationException($"Could not persist character CSPA charge: {write.ErrorMsg}.");
        return ValueTask.CompletedTask;
    }

    private async Task<IReadOnlyList<(long Recipient, int Cost)>> ApprovePlayerContactCostsAsync(
        ServiceCall call, IReadOnlyList<long> recipients, bool many, CancellationToken token)
    {
        var sender = call.Session.CharacterId ?? throw new InvalidOperationException("Contact costs require a character.");
        var rule = CalendarRulesForSender(sender, token, charMgrReadModel.ReadAsync,
            async (id, ct) => (await characters.GetAsync(id, ct))?.CorporationId ?? 0);
        var costs = new List<(long Recipient, int Cost)>();
        foreach (var recipient in recipients)
            if (await rule(recipient) == CalendarCspaRecipientRule.Charge &&
                await ReadContactCostAsync(recipient, token) is int cost && cost > 0)
                costs.Add((recipient, cost));
        var total = costs.Sum(charge => (long)charge.Cost);
        var approved = call.Kwarg("approvedCost") switch
        {
            PyInt value => value.Value,
            PyLong value => value.Value,
            _ => 0L
        };
        if (approved < total && total > 0)
        {
            if (many)
                throw MachoErrors.ThrowUserError("ContactCostNotApprovedForMany", ("costNotApprovedFor",
                    new PyList(costs.Select(charge => (PyValue)Py.Dict(
                        ("charID", new PyLong(charge.Recipient)),
                        ("totalCost", new PyLong(charge.Cost)),
                        ("approvedCost", new PyLong(0)))).ToArray())));
            throw MachoErrors.ThrowUserError("ContactCostNotApproved",
                ("totalCost", new PyLong(total)),
                ("totalCostISK", new PyStr(total.ToString("N2", System.Globalization.CultureInfo.InvariantCulture) + " ISK")));
        }
        return costs;
    }

    private static string PlayerContactOperationKey(string operation, ServiceCall call)
    {
        var callId = call.CallId switch
        {
            PyInt value => value.Value,
            PyLong value => value.Value,
            _ => 0L,
        };
        return callId > 0 ? FormattableString.Invariant($"{operation}:{call.Session.SessionId}:{callId}")
            : $"{operation}:{Guid.NewGuid():N}";
    }

    private async Task<Action?> ChargePlayerContactCostsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long sender, IReadOnlyList<(long Recipient, int Cost)> costs, string operationKey, CancellationToken token)
    {
        if (costs.Count == 0)
            return null;
        var time = now();
        var settlements = new List<WalletSettlement>();
        try
        {
            foreach (var (recipient, cost) in costs)
                settlements.Add(await economyWallets.AdjustAsync(connection, transaction, new WalletAccount(sender),
                    -cost, 0, 35, string.Empty, time, $"{operationKey}:{recipient}", "contact cost", token,
                    referenceId: recipient));
        }
        catch (InsufficientFundsException error)
        {
            throw MachoErrors.ThrowUserError("NotEnoughMoney",
                ("amount", new PyReal(costs.Sum(charge => (long)charge.Cost))),
                ("balance", new PyReal((double)(error.AvailableBalance ?? 0m))));
        }
        return () => economyWallets.AnnounceSettlements(settlements.ToArray());
    }

    internal static Func<long, ValueTask<CalendarCspaRecipientRule>> CalendarRulesForSender(
        long senderId, CancellationToken token, Func<long, CancellationToken, ValueTask<CharMgrPersonalData?>> readPersonal,
        Func<long, CancellationToken, ValueTask<long>> readCorporation)
    {
        long? senderCorporation = null;
        return async recipientId =>
        {
            var personal = await readPersonal(recipientId, token);
            if (personal?.BlockedSenders.Contains(senderId) == true)
                return CalendarCspaRecipientRule.Blocked;
            if (personal?.Contacts.Any(contact => contact.ContactId == senderId) == true)
                return CalendarCspaRecipientRule.Exempt;

            var corporation = await readCorporation(recipientId, token);
            if (corporation <= 0) return CalendarCspaRecipientRule.Charge;
            senderCorporation ??= await readCorporation(senderId, token);
            return corporation == senderCorporation ? CalendarCspaRecipientRule.Exempt : CalendarCspaRecipientRule.Charge;
        };
    }
}
