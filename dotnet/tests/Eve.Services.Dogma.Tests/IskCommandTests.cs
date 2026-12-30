using System.Globalization;
using Eve.Marshal;
using Eve.Services.Slash;
using Eve.Wallet;

namespace Eve.Services.Dogma.Tests;

public class IskCommandTests
{
    [Theory]
    [InlineData("1000000", 1000000)]
    [InlineData("0.01", 0.01)]
    public void The_amount_is_a_whole_number_of_cents(string argument, double expected)
    {
        Assert.Equal((decimal)expected, IskCommands.ParseAmount(argument));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("abc")]
    [InlineData("1.001")]
    [InlineData("1 2")]
    [InlineData("other 5")]
    public void Anything_else_is_the_usage(string argument)
    {
        Assert.Null(IskCommands.ParseAmount(argument));
    }

    [PgFact]
    public async Task The_game_master_gives_and_takes_isk_as_journal_entries_of_the_client_reference_and_the_pilot_is_told()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Isk Pilot");
        var start = (await rig.Wallets.GetAsync(pilot.CharacterId))!.Isk;
        var announced = new List<WalletBalanceChange>();
        rig.Transactions.BalanceCommitted += announced.Add;

        var gave = await rig.SlashAsync(Rig.Session(pilot.CharacterId), "/addisk 500");
        Assert.Equal($"Adjusted wallet by 500.00 ISK. New balance: {(start + 500m).ToString("N2", CultureInfo.InvariantCulture)} ISK.", gave);
        Assert.Equal(start + 500m, (await rig.Wallets.GetAsync(pilot.CharacterId))!.Isk);
        Assert.Equal(new WalletBalanceChange(pilot.CharacterId, 1000, start + 500m), Assert.Single(announced));

        Assert.Contains("-250.50 ISK", await rig.SlashAsync(Rig.Session(pilot.CharacterId), "/addisk -250.50"));
        Assert.Equal(start + 249.50m, (await rig.Wallets.GetAsync(pilot.CharacterId))!.Isk);

        var journal = (await rig.Transactions.JournalAsync(pilot.CharacterId)).Where(e => e.Reason == "gm isk").OrderBy(e => e.Id).ToList();
        Assert.Equal([500m, -250.50m], journal.Select(e => e.Amount));
        Assert.All(journal, e => Assert.Equal(IskCommands.GmCashTransferRefType, e.RefTypeId));
        Assert.Equal(3, IskCommands.GmCashTransferRefType);
        Assert.Equal([start + 500m, start + 249.50m], journal.Select(e => e.Balance));

        Assert.Equal("Wallet change failed: ISK balance would exceed the maximum.",
            await rig.SlashAsync(Rig.Session(pilot.CharacterId), "/addisk 9223372036854775807"));
        Assert.Equal(start + 249.50m, (await rig.Wallets.GetAsync(pilot.CharacterId))!.Isk);
    }

    [PgFact]
    public async Task A_session_without_a_staff_role_or_a_character_is_refused_and_the_wallet_does_not_move()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Isk Plain");
        var start = (await rig.Wallets.GetAsync(pilot.CharacterId))!.Isk;

        var plain = Rig.Session(pilot.CharacterId);
        plain.Set("accountRole", new PyLong(0));
        Assert.Equal(SlashService.NotGameMaster, await rig.SlashAsync(plain, "/addisk 100"));
        Assert.Equal("Select a character before changing wallet balance.", await rig.SlashAsync(Rig.Session(null), "/addisk 100"));
        Assert.Equal(IskCommands.AddUsage, await rig.SlashAsync(Rig.Session(pilot.CharacterId), "/addisk 0"));

        Assert.Equal(start, (await rig.Wallets.GetAsync(pilot.CharacterId))!.Isk);
        Assert.DoesNotContain((await rig.Transactions.JournalAsync(pilot.CharacterId)), e => e.Reason == "gm isk");
    }

    [PgFact]
    public async Task Wallet_and_isk_with_no_amount_show_the_balance_and_setisk_makes_the_balance_the_amount()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Wallet Pilot");
        var session = Rig.Session(pilot.CharacterId);
        var balance = (await rig.Wallets.GetAsync(pilot.CharacterId))!;
        var shown = $"Wallet balance: {balance.Isk.ToString("N2", CultureInfo.InvariantCulture)} ISK. PLEX: {balance.Plex:N0} PLEX. EverMarks: 0 EverMarks. Last ISK change:";
        Assert.StartsWith(shown, await rig.SlashAsync(session, "/wallet"));
        Assert.StartsWith($"Wallet balance: {balance.Isk.ToString("N2", CultureInfo.InvariantCulture)} ISK.", await rig.SlashAsync(session, "/isk"));

        Assert.Equal("Wallet balance set to 250,000.00 ISK.", await rig.SlashAsync(session, "/setisk 250000"));
        Assert.Equal(250000m, (await rig.Wallets.GetAsync(pilot.CharacterId))!.Isk);
        Assert.Equal("Wallet balance set to 250,000.00 ISK.", await rig.SlashAsync(session, "/setisk 250000"));
        Assert.Equal("Wallet change failed: balance cannot be negative.", await rig.SlashAsync(session, "/setisk -5"));
        Assert.Equal("Wallet change failed: ISK balance would exceed the maximum.",
            await rig.SlashAsync(session, "/setisk 9223372036854775807"));
        Assert.Equal(250000m, (await rig.Wallets.GetAsync(pilot.CharacterId))!.Isk);
        var sets = (await rig.Transactions.JournalAsync(pilot.CharacterId)).Where(e => e.Reason == "gm setisk").ToList();
        Assert.Equal(250000m - balance.Isk, Assert.Single(sets).Amount);
    }

    [PgFact]
    public async Task Setisk_waits_for_a_payment_in_progress_and_still_makes_the_balance_the_amount()
    {
        await using var rig = await Rig.CreateAsync();
        var pilot = await rig.NewCharacterAsync("Wallet Race");
        await using var connection = await rig.Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await rig.Transactions.AdjustAsync(connection, transaction, pilot.CharacterId, 700m, 0, 10, "payment", Rig.ClockMs, "race-payment");

        var set = rig.SlashAsync(Rig.Session(pilot.CharacterId), "/setisk 1000");
        await Task.Delay(300);
        Assert.False(set.IsCompleted);
        await transaction.CommitAsync();

        Assert.Equal("Wallet balance set to 1,000.00 ISK.", await set);
        Assert.Equal(1000m, (await rig.Wallets.GetAsync(pilot.CharacterId))!.Isk);
    }
}
