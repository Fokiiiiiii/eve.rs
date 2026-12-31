using Eve.Data;
using Eve.Inventory;
using Eve.Marshal;
using Eve.Npc;
using Eve.Services;
using Eve.Wallet;
using Npgsql;

namespace Eve.Services.Space.Tests;

/// <summary>An ESS store, a wallet and a bounty ledger in schemas of their own, dropped when the test is over.</summary>
internal sealed class EssRig : IAsyncDisposable
{
    public static readonly string? Url = Environment.GetEnvironmentVariable("EVE_PG_URL");

    private readonly string _walletSchema = $"ew_{Guid.NewGuid():N}"[..20];
    private readonly string _npcSchema = $"en_{Guid.NewGuid():N}"[..20];
    private readonly string _essSchema = $"es_{Guid.NewGuid():N}"[..20];
    private readonly string _inventorySchema = $"ei_{Guid.NewGuid():N}"[..20];

    private static readonly IReadOnlyDictionary<int, decimal> BondFaceValues =
        new Dictionary<int, decimal> { [55930] = 100_000m, [55931] = 10_000m, [55932] = 10_000_000m, [55933] = 1_000_000m };

    /// <summary>What the simulation says of the pilot in the system (null: not in it, or it may not link); a test sets it.</summary>
    public EssHolder? Holder { get; set; } = new(true, true, 0, 500);

    /// <summary>Overrides <see cref="Holder"/> by solar system, pilot and ESS.</summary>
    public Func<int, long, EssHolder?>? HolderOf { get; set; }
    public Func<int, long, CancellationToken, ValueTask<EssHolder?>>? AsyncHolderOf { get; set; }

    /// <summary>Whether the character holds a key (the key is taken when a bank is opened).</summary>
    public bool KeyHeld { get; set; } = true;

    /// <summary>The quadrant of the systems (null: in none).</summary>
    public string? SystemQuadrant { get; set; } = "NW";

    /// <summary>What the key removal does inside the bank's transaction (a test writes a marker there, or fails after it).</summary>
    public Func<NpgsqlConnection, NpgsqlTransaction, Task>? KeyEffect { get; set; }

    public Func<long, Task>? BondGrantEffect { get; set; }
    public Func<NpgsqlConnection, NpgsqlTransaction, int, long, CancellationToken, Task>? ScheduleReservePulse { get; set; }
    public List<long> AnnouncedBonds { get; } = [];

    /// <summary>The alliance that holds the sovereignty of the systems (null: none does).</summary>
    public long? SovereigntyOwner { get; set; }
    public Func<int, CancellationToken, ValueTask<long?>>? AsyncSovereigntyOwnerOf { get; set; }
    public int SovereigntyReads { get; private set; }

    public List<string> Log { get; } = [];

    private EssRig(NpgsqlDataSource source)
    {
        Source = source;
        Wallets = new PgWalletStore(source, _walletSchema);
        Items = new PgItemStore(source, _inventorySchema);
        Transactions = new WalletTransactions(source, _walletSchema);
        Bounties = new PgBountyStore(source, Transactions, _npcSchema, Log.Add);
        Ess = Store();
    }

    public NpgsqlDataSource Source { get; }

    public string EssSchema => _essSchema;

    public PgWalletStore Wallets { get; }
    public PgItemStore Items { get; }

    public WalletTransactions Transactions { get; }

    public PgBountyStore Bounties { get; }

    public PgEssStore Ess { get; }

    /// <summary>A store of its own with another reserve payout (the default one is the reference's).</summary>
    public PgEssStore Store(double reserveMaxPayout = EssRules.ReserveBankMaxPayout) => new(
        Source, Transactions, _essSchema, Log.Add,
        holderOf: (system, pilot, _, token) => AsyncHolderOf is { } asyncOf
            ? asyncOf(system, pilot, token) : ValueTask.FromResult(HolderOf is { } of ? of(system, pilot) : Holder),
        consumeKey: async (connection, transaction, _, _, _, _) =>
        {
            if (!KeyHeld)
            {
                return false;
            }
            if (KeyEffect is { } effect)
            {
                await effect(connection, transaction);
            }
            return true;
        },
        quadrantOf: _ => SystemQuadrant,
        sovereigntyOwnerOf: (system, token) =>
        {
            SovereigntyReads++;
            return AsyncSovereigntyOwnerOf is { } asyncOf ? asyncOf(system, token) : ValueTask.FromResult(SovereigntyOwner);
        },
        reserveMaxPayout: reserveMaxPayout,
        payReserveBonds: async (connection, transaction, _, character, shipId, share, token) =>
        {
            var (stacks, paid) = EssRules.PlanReserveBonds(share, BondFaceValues);
            var received = new List<long>();
            foreach (var (typeId, quantity) in stacks)
                received.Add(await Items.CreateAsync(connection, transaction, new NewItem(typeId, character, shipId, ItemFlags.Cargo, quantity), token));
            if (BondGrantEffect is { } effect) await effect(character);
            return (paid, () => AnnouncedBonds.AddRange(received));
        },
        scheduleReservePulse: (connection, transaction, system, due, token) =>
            ScheduleReservePulse?.Invoke(connection, transaction, system, due, token) ?? Task.CompletedTask);

    public static async Task<EssRig> CreateAsync()
    {
        var source = NpgsqlDataSource.Create(PgConnection.ForTest(Url!));
        var rig = new EssRig(source);
        await PgWalletStore.MigrateAsync(source, rig._walletSchema);
        await PgItemStore.MigrateAsync(source, rig._inventorySchema);
        await PgBountyStore.MigrateAsync(source, rig._npcSchema);
        await PgEssStore.MigrateAsync(source, rig._essSchema);
        await using (var create = source.CreateCommand($"CREATE TABLE {rig._essSchema}.key_marks (id bigserial PRIMARY KEY)"))
        {
            await create.ExecuteNonQueryAsync();
        }
        return rig;
    }

    /// <summary>The markers a key removal left in the bank's transaction (committed ones only, from another connection).</summary>
    public async Task<long> MarkerCountAsync()
    {
        await using var command = Source.CreateCommand($"SELECT count(*) FROM {_essSchema}.key_marks");
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public async Task OpenWalletAsync(long owner, decimal isk)
    {
        await using var connection = await Source.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await Wallets.OpenAsync(connection, transaction, owner, isk, 0);
        await transaction.CommitAsync();
    }

    public async Task<decimal> BalanceAsync(long owner) =>
        await Transactions.AccountBalanceAsync(new WalletAccount(owner)) ?? throw new InvalidOperationException($"no wallet for {owner}");

    /// <summary>Sets the reserve balance directly so a test can run a funded pulse.</summary>
    public async Task FundReserveAsync(int solarSystemId, decimal isk)
    {
        await using var command = Source.CreateCommand($"UPDATE {_essSchema}.systems SET reserve_value = $2 WHERE solar_system_id = $1");
        command.Parameters.AddWithValue(solarSystemId);
        command.Parameters.AddWithValue(isk);
        await command.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var schema in new[] { _walletSchema, _npcSchema, _essSchema, _inventorySchema })
        {
            await using var command = Source.CreateCommand($"DROP SCHEMA IF EXISTS {schema} CASCADE");
            await command.ExecuteNonQueryAsync();
        }
        await Source.DisposeAsync();
    }
}

public sealed class PgEssStoreTests
{
    [PgFact]
    public async Task Placement_reads_only_the_selected_systems_ball_identity()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);

        Assert.Equal((Jita, EssId, (long?)Owner), await rig.Ess.PlacementAsync(Jita));
        Assert.Null(await rig.Ess.PlacementAsync(Jita + 1));
    }

    [PgFact]
    public async Task Reserve_pulse_queues_the_next_payout_at_its_exact_deadline()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        var scheduled = new List<(int SystemId, long DueMs)>();
        rig.ScheduleReservePulse = (_, _, system, due, _) =>
        {
            scheduled.Add((system, due));
            return Task.CompletedTask;
        };
        var openedAt = Now + 1_234;
        var first = openedAt + EssRules.PulseIntervalMs;
        Assert.True((await rig.Ess.ExecuteAsync(
            Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), openedAt)).Succeeded);
        Assert.Equal(new[] { (Jita, first) }, scheduled);
        Assert.Equal(scheduled, await rig.Ess.OpenReservePulsesAsync(default));
        Assert.Empty(await rig.Ess.TickSystemAsync(Jita, first - 1, default));
        Assert.Single(await rig.Ess.TickSystemAsync(Jita, first, default));
        Assert.Empty(await rig.Ess.TickSystemAsync(Jita, first, default));
        Assert.Equal(new[] { (Jita, first), (Jita, first + EssRules.PulseIntervalMs) }, scheduled);
    }

    private const int Jita = 30000142;
    private const int Elsewhere = 30000144;
    private const long Owner = 98_000_001;
    private const long Thief = 140_000_001;
    private const long Other = 140_000_002;
    private const long EssId = 1_030_000_000_001;
    private const long Now = 1_700_000_000_000;

    private static EssMgrOperationRequest Request(EssMgrOperation operation, int system, long character, long keyTypeId = 0)
    {
        var session = new ClientSession(null);
        session.Set("shipid", new PyLong(98_000_012));
        return new EssMgrOperationRequest(operation, system, character, keyTypeId,
            new ServiceCall { Method = operation.ToString(), Args = [], Session = session });
    }

    [PgFact]
    public async Task A_bounty_in_an_ess_system_pays_its_shares_into_the_banks_and_the_rest_to_the_pilot_in_one_transaction()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        var (pilot, mainBank, reserveBank) = EssRules.SplitBounty(1001m, essOnline: true);

        var added = await rig.Bounties.RecordAsync(
            new BountyKill(Thief, Jita, 23245, 4_100_000_000_000_001, pilot), Now,
            inTransaction: (connection, transaction, token) => rig.Ess.CreditBountyShareAsync(connection, transaction, Jita, mainBank, reserveBank, token));

        Assert.False(added.AlreadyRecorded);
        Assert.Equal(550.55m, Assert.Single(await rig.Bounties.PendingAsync()).Amount);
        var state = (await rig.Ess.ReadAsync(Jita))!;
        Assert.Equal((400.40m, 50.05m), (state.MainValue, state.ReserveValue));
    }

    [PgFact]
    public async Task A_bounty_whose_bank_cannot_be_credited_is_not_recorded_for_the_pilot_either()
    {
        await using var rig = await EssRig.CreateAsync();
        var (pilot, mainBank, reserveBank) = EssRules.SplitBounty(1001m, essOnline: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Bounties.RecordAsync(
            new BountyKill(Thief, Elsewhere, 23245, 4_100_000_000_000_002, pilot), Now,
            inTransaction: (connection, transaction, token) => rig.Ess.CreditBountyShareAsync(connection, transaction, Elsewhere, mainBank, reserveBank, token)));

        Assert.Empty(await rig.Bounties.PendingAsync());
    }

    [PgFact]
    public async Task A_link_needs_a_linkable_ship_in_range_and_only_one_pilot_holds_the_main_bank()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);

        rig.Holder = null;
        var refused = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), Now);
        Assert.False(refused.Succeeded);
        Assert.Null((await rig.Ess.ReadAsync(Jita))!.MainLink);

        rig.Holder = new EssHolder(true, LinkableShip: false, 0, 500);
        Assert.False((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), Now)).Succeeded);
        rig.Holder = new EssHolder(true, true, EssRules.MaxLinkDistanceMeters + 1, 500);
        Assert.False((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), Now)).Succeeded);

        rig.Holder = new EssHolder(true, true, 4_000, 500);
        var linked = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), Now);
        Assert.True(linked.Succeeded);
        Assert.Equal(Thief, linked.State!.MainBankLink!.CharacterId);
        Assert.Equal(NpcBounty.Filetime(Now + EssRules.LinkDurationMs), linked.State.MainBankLink.CompletesAtFileTime);

        var occupied = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Other), Now + 1);
        Assert.False(occupied.Succeeded);
    }

    [PgFact]
    public async Task Only_the_thief_who_holds_the_main_bank_link_can_let_it_go()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), Now);

        var notYours = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestMainBankUnlink, Jita, Other), Now);
        Assert.False(notYours.Succeeded);
        Assert.NotNull((await rig.Ess.ReadAsync(Jita))!.MainLink);

        var released = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestMainBankUnlink, Jita, Thief), Now);
        Assert.True(released.Succeeded);
        Assert.Equal(Thief, released.RemovedMainBankLink!.CharacterId);
        Assert.Null((await rig.Ess.ReadAsync(Jita))!.MainLink);
    }

    [PgFact]
    public async Task A_reserve_bank_opens_with_a_key_of_its_quadrant_that_the_pilot_holds_and_links_and_unlinks_by_character()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);

        var notAKey = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 1), Now);
        Assert.False(notAKey.Succeeded);
        rig.SystemQuadrant = "SE";
        var otherQuadrant = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), Now);
        Assert.False(otherQuadrant.Succeeded);
        rig.SystemQuadrant = "NW";
        rig.KeyHeld = false;
        var noKey = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), Now);
        Assert.False(noKey.Succeeded);
        rig.KeyHeld = true;

        var opened = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), Now);
        Assert.True(opened.Succeeded);
        Assert.Equal((15, 15), (opened.State!.ReserveBankPulsesTotal, opened.State.ReserveBankPulsesRemaining));
        Assert.Equal(NpcBounty.Filetime(Now), opened.State.ReserveBankLastPulseInitiatedFileTime);
        var alreadyOpen = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57715), Now);
        Assert.False(alreadyOpen.Succeeded);

        var linked = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToReserveBank, Jita, Thief), Now);
        Assert.Contains(Thief, linked.State!.ReserveLinkedCharacterIds!);
        var notLinked = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestReserveBankUnlink, Jita, Other), Now);
        Assert.False(notLinked.Succeeded);
        var unlinked = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestReserveBankUnlink, Jita, Thief), Now);
        Assert.True(unlinked.Succeeded);
        Assert.DoesNotContain(Thief, unlinked.State!.ReserveLinkedCharacterIds!);
    }

    [PgFact]
    public async Task The_key_is_taken_in_the_same_transaction_that_opens_the_bank()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        rig.KeyEffect = (connection, transaction) => InsertMarkerAsync(connection, transaction, rig.EssSchema);

        var opened = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), Now);

        Assert.True(opened.Succeeded);
        Assert.Equal((15, 1L), (opened.State!.ReserveBankPulsesRemaining, await rig.MarkerCountAsync()));
    }

    [PgFact]
    public async Task A_failure_after_the_key_is_taken_takes_the_key_back_and_the_bank_stays_shut()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        rig.KeyEffect = async (connection, transaction) =>
        {
            await InsertMarkerAsync(connection, transaction, rig.EssSchema);
            throw new InvalidOperationException("the bank could not be opened");
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), Now));

        Assert.Equal((0L, 0), (await rig.MarkerCountAsync(), (await rig.Ess.ReadAsync(Jita))!.PulsesRemaining));
    }

    private static async Task InsertMarkerAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string schema)
    {
        await using var insert = connection.CreateCommand();
        insert.Transaction = transaction;
        insert.CommandText = $"INSERT INTO {schema}.key_marks DEFAULT VALUES";
        await insert.ExecuteNonQueryAsync();
    }

    [PgFact]
    public async Task A_thief_who_stays_until_the_link_completes_takes_four_fifths_of_the_bank_and_the_rest_is_destroyed()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        await rig.OpenWalletAsync(Thief, 0);
        await rig.Ess.CreditAsync(Jita, 400.40m, 0m);
        await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), Now);

        Assert.Empty(await rig.Ess.TickAsync(Now + EssRules.LinkDurationMs - 1));
        var events = await rig.Ess.TickAsync(Now + EssRules.LinkDurationMs);

        var theft = Assert.Single(events);
        Assert.Equal((EssEventKind.Theft, Thief, 320.32m), (theft.Kind, theft.CharacterId, theft.Amount));
        Assert.Equal(320.32m, await rig.BalanceAsync(Thief));
        var state = (await rig.Ess.ReadAsync(Jita))!;
        Assert.Equal((0m, (EssLinkRecord?)null), (state.MainValue, state.MainLink));
        var historyRow = Assert.IsType<PyDict>(Assert.Single(await rig.Ess.ReadClientTheftsAsync(Jita, false, CancellationToken.None)));
        Assert.Contains(historyRow.Entries, entry => entry.Key == new PyStr("characterID") && entry.Value == Py.Number(Thief));
    }

    [PgFact]
    public async Task Slow_main_link_observation_does_not_lock_the_bank_or_apply_to_an_unlinked_pilot()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), Now)).Succeeded);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.AsyncHolderOf = async (_, _, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return null;
        };
        var tick = rig.Ess.TickAsync(Now + 1);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var unlink = rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestMainBankUnlink, Jita, Thief), Now + 1);
            Assert.True((await unlink.WaitAsync(TimeSpan.FromSeconds(2))).Succeeded);
        }
        finally { release.TrySetResult(); }
        Assert.Empty(await tick.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null((await rig.Ess.ReadAsync(Jita))!.MainLink);
    }

    [PgFact]
    public async Task A_link_breaks_when_the_thief_leaves_the_system_changes_ship_or_goes_out_of_range()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        await rig.OpenWalletAsync(Thief, 0);
        await rig.Ess.CreditAsync(Jita, 400.40m, 0m);

        await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), Now);
        rig.Holder = null;
        var left = Assert.Single(await rig.Ess.TickAsync(Now + 1));
        Assert.Equal((EssEventKind.LinkEnded, EssRules.UnlinkedProximity), (left.Kind, left.Reason));

        rig.Holder = new EssHolder(true, true, 0, 500);
        await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), Now + 2);
        rig.Holder = new EssHolder(true, true, 0, 999);
        var changed = Assert.Single(await rig.Ess.TickAsync(Now + 3));
        Assert.Equal((EssEventKind.LinkEnded, EssRules.UnlinkedShipChange), (changed.Kind, changed.Reason));

        rig.Holder = new EssHolder(true, true, 0, 500);
        await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), Now + 4);
        rig.Holder = new EssHolder(true, true, EssRules.MaxLinkDistanceMeters + 1, 500);
        var far = Assert.Single(await rig.Ess.TickAsync(Now + 5));
        Assert.Equal((EssEventKind.LinkEnded, EssRules.UnlinkedProximity), (far.Kind, far.Reason));

        Assert.Equal((400.40m, 0m), ((await rig.Ess.ReadAsync(Jita))!.MainValue, await rig.BalanceAsync(Thief)));
    }

    [PgFact]
    public async Task Empty_banks_advance_together_without_sovereignty_lookups()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        await rig.Ess.RegisterAsync(Elsewhere, EssId + 1, Owner, Now);
        var due = Now + 3 * EssRules.AutoPayIntervalMs;

        Assert.Empty(await rig.Ess.TickAsync(due));
        Assert.Equal(0, rig.SovereigntyReads);
        Assert.Equal(due + EssRules.AutoPayIntervalMs, (await rig.Ess.ReadAsync(Jita))!.NextPayoutMs);
        Assert.Equal(due + EssRules.AutoPayIntervalMs, (await rig.Ess.ReadAsync(Elsewhere))!.NextPayoutMs);
    }

    [PgFact]
    public async Task Empty_main_bank_with_an_active_link_advances_without_a_sovereignty_lookup()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        var due = Now + EssRules.AutoPayIntervalMs;
        var link = await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), due - 1);
        Assert.True(link.Succeeded);

        Assert.Empty(await rig.Ess.TickAsync(due));
        var state = (await rig.Ess.ReadAsync(Jita))!;
        Assert.NotNull(state.MainLink);
        Assert.Equal(due + EssRules.AutoPayIntervalMs, state.NextPayoutMs);
        Assert.Equal(0, rig.SovereigntyReads);
    }

    [PgFact]
    public async Task Slow_sovereignty_lookup_does_not_block_a_bounty_credit()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        await rig.OpenWalletAsync(Owner, 0);
        await rig.Ess.CreditAsync(Jita, 10m, 0m);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.AsyncSovereigntyOwnerOf = async (_, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return Owner;
        };
        var tick = rig.Ess.TickAsync(Now + EssRules.AutoPayIntervalMs);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await rig.Ess.CreditAsync(Jita, 5m, 0m).WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { release.TrySetResult(); }
        await tick.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(15m, await rig.BalanceAsync(Owner));
    }

    [PgFact]
    public async Task The_owner_is_the_sovereignty_holder_when_there_is_one_and_is_paid_the_main_bank_on_the_clock()
    {
        const long Sovereign = 555_000_001;
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        await rig.OpenWalletAsync(Owner, 0);
        await rig.OpenWalletAsync(Sovereign, 0);
        await rig.Ess.CreditAsync(Jita, 400.40m, 0m);
        rig.SovereigntyOwner = Sovereign;

        Assert.Empty(await rig.Ess.TickAsync(Now + EssRules.AutoPayIntervalMs - 1));
        var paid = Assert.Single(await rig.Ess.TickAsync(Now + EssRules.AutoPayIntervalMs));

        Assert.Equal((EssEventKind.Changed, Sovereign, 400.40m), (paid.Kind, paid.CharacterId, paid.Amount));
        Assert.Equal(400.40m, await rig.BalanceAsync(Sovereign));
        Assert.Equal(0m, await rig.BalanceAsync(Owner));
        var state = (await rig.Ess.ReadAsync(Jita))!;
        Assert.Equal((0m, Now + 2 * EssRules.AutoPayIntervalMs), (state.MainValue, state.NextPayoutMs));
        var client = PgEssStore.ToClient(state);
        Assert.Equal(NpcBounty.Filetime(Now + 2 * EssRules.AutoPayIntervalMs), client.NextScheduledAutopaymentFileTime);
        Assert.Equal(NpcBounty.Filetime(Now + EssRules.AutoPayIntervalMs), client.LastAutopaymentFileTime);
    }

    [PgFact]
    public async Task An_owner_who_cannot_take_the_payout_keeps_the_money_and_is_paid_when_it_can()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        await rig.Ess.CreditAsync(Jita, 400.40m, 0m);

        var events = await rig.Ess.TickAsync(Now + EssRules.AutoPayIntervalMs);

        Assert.Empty(events);
        Assert.Equal(400.40m, (await rig.Ess.ReadAsync(Jita))!.MainValue);
        Assert.Contains(rig.Log, line => line.Contains("could not be worked and is retried", StringComparison.Ordinal));
        await rig.OpenWalletAsync(Owner, 0);
        await rig.Ess.TickAsync(Now + EssRules.AutoPayIntervalMs);
        Assert.Equal(400.40m, await rig.BalanceAsync(Owner));
    }

    [PgFact]
    public async Task An_unpayable_owner_does_not_stop_the_links_of_the_system()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, Owner, Now);
        await rig.Ess.CreditAsync(Jita, 400.40m, 0m);
        var payoutMs = Now + EssRules.AutoPayIntervalMs;
        Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), payoutMs - 1)).Succeeded);
        rig.Holder = null;

        var ended = Assert.Single(await rig.Ess.TickAsync(payoutMs));

        Assert.Equal(EssEventKind.LinkEnded, ended.Kind);
        Assert.Null((await rig.Ess.ReadAsync(Jita))!.MainLink);
    }

    [PgFact]
    public async Task Reserve_pilot_observations_can_progress_together()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, null, Now);
        Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), Now)).Succeeded);
        foreach (var pilot in new[] { Thief, Other })
            Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToReserveBank, Jita, pilot), Now)).Succeeded);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        rig.AsyncHolderOf = async (_, _, token) =>
        {
            if (Interlocked.Increment(ref started) == 2) bothStarted.TrySetResult();
            await release.Task.WaitAsync(token);
            return rig.Holder;
        };
        var tick = rig.Ess.TickAsync(Now + EssRules.PulseIntervalMs);
        try { await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
        finally { release.TrySetResult(); }
        await tick.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, (await rig.Ess.ReadAsync(Jita))!.ReserveLinked.Count);
    }

    [PgFact]
    public async Task Reserve_observation_does_not_lock_the_bank_and_rechecks_a_replaced_link()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, null, Now);
        Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), Now)).Succeeded);
        Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToReserveBank, Jita, Thief), Now)).Succeeded);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.AsyncHolderOf = async (_, _, token) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            return null;
        };
        var due = Now + EssRules.PulseIntervalMs;
        var tick = rig.Ess.TickAsync(due);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var unlink = rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestReserveBankUnlink, Jita, Thief), due);
            Assert.True((await unlink.WaitAsync(TimeSpan.FromSeconds(2))).Succeeded);
            rig.AsyncHolderOf = null;
            Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToReserveBank, Jita, Thief), Now)).Succeeded);
        }
        finally { release.TrySetResult(); }
        var events = await tick.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(events, item => item.Kind == EssEventKind.ReserveLinkEnded);
        var state = (await rig.Ess.ReadAsync(Jita))!;
        Assert.Contains(Thief, state.ReserveLinked);
        Assert.Equal(14, state.PulsesRemaining);
    }

    [PgFact]
    public async Task A_pilot_who_left_the_reserve_bank_is_unlinked_and_paid_no_more()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, null, Now);
        await rig.FundReserveAsync(Jita, 1_000_000m);
        rig.HolderOf = (_, _) => new EssHolder(true, true, 0, 500);
        Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), Now)).Succeeded);
        foreach (var pilot in new[] { Thief, Other })
            Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToReserveBank, Jita, pilot), Now)).Succeeded);
        rig.HolderOf = (_, pilot) => pilot == Thief ? new EssHolder(true, true, 0, 501) : null;

        var events = await rig.Ess.TickAsync(Now + EssRules.PulseIntervalMs);

        Assert.Equal([(Other, EssRules.UnlinkedProximity), (Thief, EssRules.UnlinkedShipChange)],
            events.Where(e => e.Kind == EssEventKind.ReserveLinkEnded).Select(e => (e.CharacterId, e.Reason)).OrderBy(e => e.CharacterId == Thief));
        var state = (await rig.Ess.ReadAsync(Jita))!;
        Assert.Empty(state.ReserveLinked);
        Assert.Equal((1_000_000m, 14), (state.ReserveValue, state.PulsesRemaining));
    }

    [PgFact]
    public async Task A_system_whose_pilots_cannot_be_read_does_not_stop_the_other_systems()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, null, Now);
        await rig.Ess.RegisterAsync(Jita + 1, EssId + 1, Owner, Now);
        await rig.OpenWalletAsync(Owner, 0);
        await rig.Ess.CreditAsync(Jita + 1, 10m, 0m);
        Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToMainBank, Jita, Thief), Now)).Succeeded);
        rig.HolderOf = (_, _) => throw new InvalidOperationException("space is not available");

        var paid = Assert.Single(await rig.Ess.TickAsync(Now + EssRules.AutoPayIntervalMs));

        Assert.Equal((Jita + 1, 10m), (paid.SolarSystemId, paid.Amount));
    }

    [PgFact]
    public async Task Reserve_link_does_not_read_history_and_the_history_rpc_returns_the_latest_payouts()
    {
        await using var rig = await EssRig.CreateAsync();
        await rig.Ess.RegisterAsync(Jita, EssId, null, Now);
        await rig.FundReserveAsync(Jita, 1000m);
        Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), Now)).Succeeded);
        await using (var seed = rig.Source.CreateCommand($"""
            INSERT INTO {rig.EssSchema}.thefts (solar_system_id, bank, character_id, amount, at_ms)
            SELECT {Jita}, 'reserve', {Thief}, n, {Now} + n FROM generate_series(1, 51) AS n;
            """))
            await seed.ExecuteNonQueryAsync();

        await using var locker = await rig.Source.OpenConnectionAsync();
        await using var transaction = await locker.BeginTransactionAsync();
        await using (var tableLock = new NpgsqlCommand($"LOCK TABLE {rig.EssSchema}.thefts IN ACCESS EXCLUSIVE MODE", locker, transaction))
            await tableLock.ExecuteNonQueryAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.True((await rig.Ess.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToReserveBank, Jita, Thief), Now, timeout.Token)).Succeeded);
        await transaction.RollbackAsync();

        var rpc = new EssMgrService(new(ReadTheftsAsync: rig.Ess.ReadClientTheftsAsync));
        var session = new ClientSession();
        session.Set("solarsystemid2", new PyInt(Jita));
        var history = Assert.IsType<PyList>(await rpc.GetReserveBankTheftsForClientSolarSystem(
            new ServiceCall { Session = session, Method = "GetReserveBankTheftsForClientSolarSystem", Args = [] }));
        Assert.Equal(50, history.Items.Count);
        Assert.DoesNotContain(history.Items, row => Assert.IsType<PyDict>(row).Entries.Any(entry =>
            entry.Key == new PyStr("lastTheft") && entry.Value == Py.FileTimeLong(NpcBounty.Filetime(Now + 1))));
        await using var count = rig.Source.CreateCommand($"SELECT count(*) FROM {rig.EssSchema}.thefts");
        Assert.Equal(51L, await count.ExecuteScalarAsync());
    }

    [PgFact]
    public async Task Reserve_pulse_grants_only_whole_bonds_in_each_linked_ship_and_retains_unpaid_cash()
    {
        foreach (var pilots in new[] { 2, 3 })
        {
            await using var rig = await EssRig.CreateAsync();
            var store = rig.Store(reserveMaxPayout: 3_000_000);
            await store.RegisterAsync(Jita, EssId, null, Now);
            await rig.FundReserveAsync(Jita, 20_000.01m);
            rig.HolderOf = (_, character) => new EssHolder(true, true, 0, 500 + character - Thief);
            await store.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), Now);
            for (var index = 0; index < pilots; index++)
                await store.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToReserveBank, Jita, Thief + index), Now);
            await store.TickAsync(Now + EssRules.PulseIntervalMs);
            var state = (await store.ReadAsync(Jita))!;
            Assert.Equal(pilots == 2 ? 0.01m : 20_000.01m, state.ReserveValue);
            Assert.Equal(14, state.PulsesRemaining);
            Assert.Equal(pilots == 2 ? 2 : 0, rig.AnnouncedBonds.Count);
            for (var index = 0; index < pilots; index++)
            {
                var cargo = await rig.Items.OwnedByAsync(Thief + index);
                if (pilots == 3) Assert.Empty(cargo);
                else
                {
                    var bond = Assert.Single(cargo);
                    Assert.Equal((55931, 500L + index, ItemFlags.Cargo, 1L), (bond.TypeId, bond.LocationId, bond.Flag, bond.Quantity));
                }
            }
            await using var read = rig.Source.CreateCommand($"SELECT amount FROM {rig.EssSchema}.thefts WHERE bank='reserve' ORDER BY character_id");
            await using var reader = await read.ExecuteReaderAsync();
            var shares = new List<decimal>();
            while (await reader.ReadAsync()) shares.Add(reader.GetDecimal(0));
            Assert.Equal(pilots == 2 ? new[] { 10_000m, 10_000m } : Array.Empty<decimal>(), shares);
            await reader.DisposeAsync();
            await store.TickAsync(Now + 2 * EssRules.PulseIntervalMs);
            Assert.Equal(13, (await store.ReadAsync(Jita))!.PulsesRemaining);
        }
    }

    [PgFact]
    public async Task A_partial_bond_grant_rolls_back_and_concurrent_retries_pay_the_pulse_once()
    {
        await using var rig = await EssRig.CreateAsync();
        var store = rig.Store(reserveMaxPayout: 3_000_000);
        await store.RegisterAsync(Jita, EssId, null, Now);
        await rig.FundReserveAsync(Jita, 20_000.01m);
        rig.HolderOf = (_, character) => new EssHolder(true, true, 0, 500 + character - Thief);
        await store.ExecuteAsync(Request(EssMgrOperation.RequestUnlockReserveBank, Jita, Thief, keyTypeId: 57714), Now);
        await store.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToReserveBank, Jita, Thief), Now);
        await store.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToReserveBank, Jita, Other), Now);

        var firstPulse = Now + EssRules.PulseIntervalMs;
        rig.BondGrantEffect = character => character == Other
            ? Task.FromException(new InvalidOperationException("Test failure after inserting both stacks."))
            : Task.CompletedTask;
        Assert.Empty(await store.TickAsync(firstPulse));
        Assert.Empty(rig.AnnouncedBonds);
        Assert.Empty(await rig.Items.OwnedByAsync(Thief));
        Assert.Empty(await rig.Items.OwnedByAsync(Other));
        Assert.Empty(await store.ReadClientTheftsAsync(Jita, true, CancellationToken.None));
        var rolledBack = (await store.ReadAsync(Jita))!;
        Assert.Equal((20_000.01m, 15), (rolledBack.ReserveValue, rolledBack.PulsesRemaining));

        rig.BondGrantEffect = null;
        await Task.WhenAll(store.TickAsync(firstPulse), rig.Store(reserveMaxPayout: 3_000_000).TickAsync(firstPulse));
        Assert.Equal(2, rig.AnnouncedBonds.Count);
        Assert.Single(await rig.Items.OwnedByAsync(Thief));
        Assert.Single(await rig.Items.OwnedByAsync(Other));
        Assert.Equal(2, (await store.ReadClientTheftsAsync(Jita, true, CancellationToken.None)).Count);
        var paid = (await store.ReadAsync(Jita))!;
        Assert.Equal((0.01m, 14), (paid.ReserveValue, paid.PulsesRemaining));

        var expires = Now + 15 * EssRules.PulseIntervalMs;
        await store.TickAsync(expires);
        var expired = (await store.ReadAsync(Jita))!;
        Assert.Equal((0.01m, 0), (expired.ReserveValue, expired.PulsesRemaining));
        Assert.Null(expired.NextPulseMs);
        Assert.Empty(expired.ReserveLinked);
        Assert.False((await store.ExecuteAsync(Request(EssMgrOperation.AttemptLinkToReserveBank, Jita, Thief), expires)).Succeeded);
    }
}
