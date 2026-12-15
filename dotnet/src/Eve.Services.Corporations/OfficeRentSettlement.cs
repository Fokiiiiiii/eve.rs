using Eve.Corporations;
using Eve.Wallet;
using Npgsql;

namespace Eve.Services.Corporations;

public static class OfficeRentSettlement
{
    public const int OfficeRentReferenceType = 13;

    public static async Task<IReadOnlyList<WalletBalanceChange>> SettleAsync(WalletTransactions wallets, NpgsqlConnection connection, NpgsqlTransaction transaction,
        CorporationOfficeRentBill bill, WalletAccount payer, long creditorId, long paidAtMs, CancellationToken cancellationToken)
    {
        if (bill.AmountIsk <= 0) return [];
        var debit = await wallets.AdjustAsync(connection, transaction, payer, -bill.AmountIsk, creditorId, OfficeRentReferenceType,
            "Corporation office rental", paidAtMs, $"office-rent-bill:{bill.BillId}:payment", "office_rental_fee", cancellationToken,
            referenceId: bill.StationId);
        await wallets.EnsureAsync(connection, transaction, creditorId, cancellationToken);
        var creditor = new WalletAccount(creditorId);
        var credit = await wallets.AdjustAsync(connection, transaction, creditor, bill.AmountIsk, payer.OwnerId, OfficeRentReferenceType,
            "Corporation office rental", paidAtMs, $"office-rent-bill:{bill.BillId}:credit", "office_rental_fee", cancellationToken,
            referenceId: bill.StationId);

        if (payer == creditor && !debit.Replayed && !credit.Replayed) return [];
        var changes = new List<WalletBalanceChange>(2);
        if (!debit.Replayed)
            changes.Add(new(payer.OwnerId, payer.AccountKey, debit.Entries[0].Balance));
        if (!credit.Replayed)
            changes.Add(new(creditor.OwnerId, creditor.AccountKey, credit.Entries[0].Balance));
        return changes;
    }
}
