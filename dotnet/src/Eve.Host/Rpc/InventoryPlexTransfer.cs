using Eve.Characters;
using Eve.Inventory;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;
using Eve.Services.Inventory;
using Eve.Ships;
using Eve.Trade;
using Eve.Wallet;

namespace Eve.Host;

internal sealed partial class CharacterServicesComposition
{
    private const int PlexType = 44992;

    private async Task<bool> IsPlexDepositSourceAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction transaction,
        Item stack, long character, long? docked, long? activeShip, long? solarSystem, CancellationToken token)
    {
        if (await items.IsInCustodyAsync(connection, transaction, stack, token))
            return false;
        var seen = new HashSet<long>();
        var current = stack;
        while (seen.Add(current.Id) && current.OwnerId == character && current.TypeId != 60 && current.Flag != ItemFlags.Locked)
        {
            if (current.LocationId == docked && current.Flag == ItemFlags.Hangar)
                return true;
            if (current.Id == activeShip && docked is null && current.LocationId == solarSystem)
                return true;
            if (await items.LockAndGetAsync(connection, transaction, current.LocationId, token) is not { Singleton: true } parent)
                return false;
            if (parent.Id == activeShip && current.Flag != CharacterShips.CargoFlag)
                return false;
            current = parent;
        }
        return false;
    }

    private async Task<PlexInventoryTransfer> TransferInventoryPlexAsync(ServiceCall call, bool deposit)
    {
        var prefix = deposit ? "PlexDeposit" : "PlexWithdrawal";
        PlexInventoryTransfer Failed(string reason) => new(0, 0, Error: prefix + reason);
        if (call.Session.UserId is not { } account || account is <= 0 or > int.MaxValue
            || call.Session.CharacterId is not { } character || character <= 0)
            return Failed("AccountNotFound");

        static long? Number(PyValue value) => value switch
        {
            PyInt i => i.Value,
            PyLong l => l.Value,
            _ => null,
        };

        var quantity = Number(call.Arg(deposit ? 2 : 0));
        if (quantity is not > 0)
            return Failed("InvalidAmount");
        var amount = quantity.Value;
        var location = Number(call.Arg(deposit ? 0 : 1));
        var invoice = JsSemantics.StringValue(call.Arg(deposit ? 3 : 2));
        var itemId = deposit ? Number(call.Arg(1)) ?? 0 : 0;
        var flag = deposit ? 0 : Number(call.Arg(3)) ?? 0;
        var otherParty = Number(call.Arg(4));
        var docked = call.Session.DockedLocationId;
        var activeShip = call.Session.GetInt("shipid");
        var cargo = location == activeShip && activeShip is > 0 && flag == CharacterShips.CargoFlag;
        var officeDestination = !deposit && invoice == "VaultToInventory" && docked is > 0
            && location is > 0 && flag is >= ItemFlags.CorpSAG1 and <= ItemFlags.CorpSAG7;
        var trade = !deposit && invoice == "VaultToDirectTrade";
        var tradeDestination = trade && location is > 0 && docked is > 0 && otherParty is > 0
            && characterSessions.Of(otherParty.Value)?.DockedLocationId == docked && tradeAuthority is not null;
        if (deposit
            ? invoice != "InventoryToVault" || docked != location
            : !tradeDestination && (invoice is not ("VaultToInventory" or "VaultToMarket")
                || !(cargo || officeDestination || docked is > 0 && location == docked && flag == ItemFlags.Hangar)))
            return Failed("InternalError");

        var token = call.Cancellation;
        var sessionId = call.Session.SessionId;
        var callId = Number(call.CallId) ?? 0;
        var inventoryReceipt = sessionId != 0 && callId > 0;
        var arguments = FormattableString.Invariant($"{character}:{invoice}:{location}:{itemId}:{amount}:{flag}:{otherParty}");
        var withdrawalReceipt = !deposit && !inventoryReceipt
            ? FormattableString.Invariant($"{sessionId}:{(callId == 0 && call.CallId is not PyStr ? arguments : call.CallId.ToString())}")
            : null;
        try
        {
            await using var connection = await source.OpenConnectionAsync(token);
            await using var transaction = await connection.BeginTransactionAsync(token);
            if (cargo || deposit)
                await CharacterShips.LockAsync(connection, transaction, character, token);
            await PgCharacterStore.LockAccountAsync(connection, transaction, (int)account, token);
            var owners = await characters.PlexOwnerIdsAsync((int)account, token, connection, transaction, character);
            if (!owners.Contains(character))
                return Failed("AccountNotFound");
            if (inventoryReceipt &&
                await wallets.ReadPlexInventoryTransferAsync(connection, transaction, account, sessionId, callId, token) is { } replay)
                return replay.Arguments == arguments ? new(replay.EntryId, replay.ItemId) : Failed("InternalError");

            if (withdrawalReceipt is not null &&
                await wallets.ReadPlexWithdrawalAsync(connection, transaction, account, withdrawalReceipt, token) is { } prior)
                return prior.Arguments == arguments ? new(prior.EntryId, prior.ItemId) : Failed("InternalError");

            PlexVaultEntry entry;
            ItemChanged? change = null;
            NpcCorporationOffice? office = null;
            TradeChange? tradeChange = null;
            if (deposit)
            {
                if (await items.LockAndGetAsync(connection, transaction, itemId, token) is not
                        { TypeId: PlexType, Singleton: false, BlueprintLocked: false } stack
                    || stack.OwnerId != character || stack.Quantity < amount
                    || !await IsPlexDepositSourceAsync(connection, transaction, stack, character, docked, activeShip,
                        call.Session.GetInt("solarsystemid"), token))
                    return Failed("InvalidAmount");

                var remaining = stack.Quantity - amount;
                if (remaining == 0)
                    await items.DeleteAsync(connection, transaction, stack.Id, token);
                else
                    await items.SetQuantityAsync(connection, transaction, stack.Id, remaining, token);
                change = new(stack with { Quantity = remaining, LocationId = remaining == 0 ? CharacterShips.JunkLocation : stack.LocationId },
                    stack.LocationId, stack.Flag, stack.Quantity);
                entry = await wallets.CreditPlexVaultAsync(connection, transaction, account, owners, character, amount, now(), token);
            }
            else
            {
                if (tradeDestination)
                {
                    itemId = await items.CreateAsync(connection, transaction, new NewItem(PlexType, character, docked!.Value, ItemFlags.Hangar, amount), token);
                    tradeChange = await tradeAuthority!.StagePlexWithdrawalAsync(connection, transaction, location!.Value,
                        character, otherParty!.Value, docked.Value, itemId, token);
                }
                else if (cargo)
                {
                    await dogma.EnsureTypesAsync([PlexType], token);
                    if (await ships.GrantToShipCargoAsync(connection, transaction, character, location!.Value,
                            PlexType, amount, token, merge: false, checkCapacity: true) is not { Count: 1 } changes)
                        return Failed("InternalError");
                    change = changes[0];
                }
                else
                {
                    var destination = docked!.Value;
                    if (call.Session.DockedLocationId != destination || stations.Get(destination) is null &&
                        await structureStore.GetAsync(connection, transaction, destination, true, token) is not { Snapshot.DestroyedMs: <= 0 })
                        return Failed("InternalError");

                    var owner = character;
                    if (officeDestination)
                    {
                        var corporation = call.Session.GetInt("corporationID") is > 0 and var sessionCorporation
                            ? sessionCorporation : call.Session.GetInt("corpid") ?? 0;
                        if (corporation <= 0 ||
                            await corporations.GetForUpdateAsync(connection, transaction, corporation, token) is not { IsNpc: false, Deleted: false } ||
                            await corporations.MemberAsync(character, token) is not { CorporationId: var membership } || membership != corporation ||
                            await corporationOfficeStore.GetAsync(connection, transaction, corporation, destination, true, token) is not { } rented ||
                            location != rented.OfficeId && location != rented.OfficeFolderId)
                            return Failed("InternalError");
                        office = new(rented.OfficeId, rented.OfficeFolderId, corporation, destination);
                        owner = corporation;
                    }

                    itemId = await items.CreateAsync(connection, transaction, new NewItem(PlexType, owner, destination, (int)flag, amount), token);
                    change = new(new Item(itemId, PlexType, owner, destination, (int)flag, amount, false, null), 0, 0, amount);
                }
                entry = await wallets.DebitPlexVaultAsync(connection, transaction, account, owners, character, amount, now(), token);
            }

            if (deposit || invoice == "VaultToInventory")
            {
                var details = new PlexInvoice(Guid.NewGuid(), 1021278, deposit ? 1021300 : 1021301, character);
                await wallets.RecordPlexInvoiceAsync(connection, transaction, account, entry.Id, details, token);
            }
            else if (tradeDestination)
            {
                var details = new PlexInvoice(Guid.NewGuid(), 1021780, 1021857, character,
                    OtherCharacterId: otherParty);
                await wallets.RecordPlexInvoiceAsync(connection, transaction, account, entry.Id, details, token);
            }
            else if (invoice == "VaultToMarket")
            {
                var details = new PlexInvoice(Guid.NewGuid(), 1021780, 1021301, character);
                await wallets.RecordPlexInvoiceAsync(connection, transaction, account, entry.Id, details, token);
            }

            itemId = change?.After.Id ?? itemId;
            _ = checked(entry.ResultingBalance * 100);
            _ = checked(entry.Amount * 100);
            if (inventoryReceipt)
                await wallets.RecordPlexInventoryTransferAsync(connection, transaction, entry.Id, sessionId, callId,
                    arguments, itemId, token);
            else if (withdrawalReceipt is not null)
                await wallets.SavePlexWithdrawalAsync(connection, transaction, account, entry.Id, withdrawalReceipt, arguments, itemId, token);
            await transaction.CommitAsync(token);
            notices.Publish(PublicGateway.PlexVaultGateway.BalanceChangedNotice,
                PublicGateway.PlexVaultGateway.EncodeBalanceChanged(entry), account: account);
            if (tradeChange is not null && tradeMgrService is { } manager)
                await manager.AnnouncePlexWithdrawalAsync(tradeChange, CancellationToken.None);
            return new(entry.Id, itemId, change, Office: office);
        }
        catch (TradeRefusedException)
        {
            return Failed("InternalError");
        }
        catch (Npgsql.PostgresException error) when (error.SqlState is PgItemStore.SecurePasswordRequired or PgItemStore.SecureItemLocked)
        {
            return Failed("InvalidAmount");
        }
        catch (InsufficientFundsException)
        {
            return Failed("InsufficientFunds");
        }
        catch (WalletNotFoundException)
        {
            return Failed("AccountNotFound");
        }
        catch (OverflowException)
        {
            return Failed("InvalidAmount");
        }
    }
}
