using Eve.Characters;
using Eve.Macho;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Core;
using Eve.Wallet;
using Npgsql;
using System.Threading.Channels;

namespace Eve.Services.Core.Tests;

public sealed class MilestoneMgrServiceTests
{
    private const long Account = 77_020;
    private const long Pilot = 900_020;
    private const int MilestoneId = 1;

    private sealed class Store : ILoginMilestoneStore
    {
        public LoginMilestoneStore.Progress Saved;
        public readonly Channel<LoginMilestoneStore.Progress> Writes = Channel.CreateUnbounded<LoginMilestoneStore.Progress>();
        public bool FailBeforeWrite;
        public bool FailAfterWrite;
        public Task<LoginMilestoneStore.Progress> ReadAsync(long accountId, CancellationToken cancellationToken) =>
            Task.FromResult(Saved);

        public Task WriteAsync(long accountId, LoginMilestoneStore.Progress progress, long nowMs, CancellationToken cancellationToken)
        {
            if (FailBeforeWrite)
            {
                FailBeforeWrite = false;
                throw new IOException("Write failed");
            }
            Saved = progress;
            Writes.Writer.TryWrite(progress);
            if (FailAfterWrite)
            {
                FailAfterWrite = false;
                throw new IOException("Write acknowledgement lost");
            }
            return Task.CompletedTask;
        }

        public Task<bool> ClaimAsync(long accountId, long characterId, int milestoneId, decimal reward, long nowMs,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class Sink : IPacketSink
    {
        public readonly Channel<string> Names = Channel.CreateUnbounded<string>();
        public void Send(PyValue packet)
        {
            var state = ((PyTuple)((PyObject)packet).Args).Items;
            var address = ((PyTuple)((PyObject)state[2]).Args).Items;
            Names.Writer.TryWrite(JsSemantics.StringValue(address[1])!);
        }
    }

    private static Task LogOn(MilestoneMgrService service, ClientSession session) =>
        service.ProcessCharacterLogon(new ServiceCall { Method = "ProcessCharacterLogon", Session = session, Args = [] }).AsTask();

    private static LocalTimers ControlledTimers(Channel<TaskCompletionSource> waits) => new(delay: (_, token) =>
    {
        var wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        waits.Writer.TryWrite(wake);
        return wake.Task.WaitAsync(token);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_freezes_online_time_even_if_the_save_acknowledgement_is_lost(bool fail)
    {
        const long previous = LoginMilestoneStore.DurationMs - 60_000;
        var store = new Store { Saved = new(previous, false, false) };
        long now = 0;
        var waits = new List<TimeSpan>();
        using var timers = new LocalTimers(delay: (delay, token) =>
        {
            waits.Add(delay);
            return Task.Delay(Timeout.InfiniteTimeSpan, token);
        });
        var service = new MilestoneMgrService(store, timers, () => now);
        var first = new ClientSession { UserId = Account, CharacterId = Pilot };
        await LogOn(service, first);
        now = 12345;
        store.FailAfterWrite = fail;
        await service.OnSessionDisconnectedAsync(first);
        now += LoginMilestoneStore.DurationMs;
        var next = new ClientSession { UserId = Account, CharacterId = Pilot };
        await LogOn(service, next);
        await service.OnCharacterLeavingAsync(first, Pilot, default);
        Assert.Equal(TimeSpan.FromMilliseconds(LoginMilestoneStore.DurationMs - previous - 12345), waits[^1]);
        now += 1000;
        await service.OnCharacterLeavingAsync(next, Pilot, default);
        Assert.Equal(new LoginMilestoneStore.Progress(previous + 13345, false, false), store.Saved);
    }

    [Fact]
    public async Task Restart_resumes_the_last_online_checkpoint_without_counting_downtime()
    {
        var store = new Store();
        long now = 0;
        long elapsed = 0;
        var waits = Channel.CreateUnbounded<TaskCompletionSource>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (var timers = ControlledTimers(waits))
        {
            var service = new MilestoneMgrService(store, timers, () => now, () => elapsed);
            await LogOn(service, new ClientSession { UserId = Account, CharacterId = Pilot });
            _ = await store.Writes.Reader.ReadAsync(timeout.Token);
            now = LoginMilestoneStore.DurationMs;
            elapsed = 60_000;
            (await waits.Reader.ReadAsync(timeout.Token)).SetResult();
            Assert.Equal(new LoginMilestoneStore.Progress(elapsed, false, false), await store.Writes.Reader.ReadAsync(timeout.Token));
            _ = await waits.Reader.ReadAsync(timeout.Token);
        }

        now += LoginMilestoneStore.DurationMs;
        using var restartedTimers = new LocalTimers();
        elapsed = 0;
        var restarted = new MilestoneMgrService(store, restartedTimers, () => now, () => elapsed);
        var next = new ClientSession { UserId = Account, CharacterId = Pilot };
        await LogOn(restarted, next);
        now -= 60_000;
        elapsed += 500;
        await restarted.OnSessionDisconnectedAsync(next);
        Assert.Equal(new LoginMilestoneStore.Progress(60_500, false, false), store.Saved);
    }

    [Fact]
    public async Task Disconnect_saves_only_the_time_since_the_periodic_checkpoint_in_addition_to_the_saved_total()
    {
        var store = new Store();
        long elapsed = 0;
        var waits = Channel.CreateUnbounded<TaskCompletionSource>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var timers = ControlledTimers(waits);
        var service = new MilestoneMgrService(store, timers, () => 0, () => elapsed);
        var session = new ClientSession { UserId = Account, CharacterId = Pilot };
        await LogOn(service, session);
        _ = await store.Writes.Reader.ReadAsync(timeout.Token);

        elapsed = 60_000;
        (await waits.Reader.ReadAsync(timeout.Token)).SetResult();
        Assert.Equal(new LoginMilestoneStore.Progress(60_000, false, false), await store.Writes.Reader.ReadAsync(timeout.Token));
        var nextCheckpoint = await waits.Reader.ReadAsync(timeout.Token);

        elapsed += 12_345;
        await service.OnSessionDisconnectedAsync(session);
        await service.OnCharacterLeavingAsync(session, Pilot, default);
        nextCheckpoint.TrySetResult();

        Assert.Equal(new LoginMilestoneStore.Progress(72_345, false, false), await store.Writes.Reader.ReadAsync(timeout.Token));
        Assert.False(store.Writes.Reader.TryRead(out _));
        Assert.Equal(0, timers.Count);
    }

    [Fact]
    public async Task Failed_logoff_write_retries_offline_using_the_original_cutoff()
    {
        var store = new Store();
        long now = 0;
        var waits = Channel.CreateUnbounded<TaskCompletionSource>();
        using var timers = ControlledTimers(waits);
        var service = new MilestoneMgrService(store, timers, () => now);
        var session = new ClientSession { UserId = Account, CharacterId = Pilot };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await LogOn(service, session);
        _ = await waits.Reader.ReadAsync(timeout.Token);
        _ = await store.Writes.Reader.ReadAsync(timeout.Token);
        now = 1500;
        store.FailBeforeWrite = true;
        await service.OnCharacterLeavingAsync(session, Pilot, default);
        now += LoginMilestoneStore.DurationMs;
        await service.OnSessionDisconnectedAsync(session);
        (await waits.Reader.ReadAsync(timeout.Token)).SetResult();
        Assert.Equal(new LoginMilestoneStore.Progress(1500, false, false), await store.Writes.Reader.ReadAsync(timeout.Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_achievement_write_retries_and_notifies_only_after_success(bool lostAcknowledgement)
    {
        var store = new Store();
        long now = 0;
        var waits = Channel.CreateUnbounded<TaskCompletionSource>();
        using var timers = ControlledTimers(waits);
        var sink = new Sink();
        var session = new ClientSession(sink) { UserId = Account, CharacterId = Pilot };
        var service = new MilestoneMgrService(store, timers, () => now);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await LogOn(service, session);
        Assert.Equal("OnMilestoneTimerStarted", await sink.Names.Reader.ReadAsync(timeout.Token));
        now = LoginMilestoneStore.DurationMs;
        store.FailAfterWrite = lostAcknowledgement;
        store.FailBeforeWrite = !lostAcknowledgement;
        (await waits.Reader.ReadAsync(timeout.Token)).SetResult();
        var retry = await waits.Reader.ReadAsync(timeout.Token);
        Assert.Equal(lostAcknowledgement, store.Saved.Achieved);
        Assert.False(sink.Names.Reader.TryRead(out _));
        retry.SetResult();
        Assert.Equal("OnLoginMilestoneAchieved", await sink.Names.Reader.ReadAsync(timeout.Token));
        Assert.Equal(new LoginMilestoneStore.Progress(now, true, false), store.Saved);
        Assert.Equal(0, timers.Count);
    }

    /// <summary>A claim pays the reward once: the milestone reached is paid when claimed, a second claim pays nothing, and the claim survives a restart.</summary>
    [PgFact]
    public async Task A_reached_milestone_is_paid_once_and_the_claim_survives_a_restart()
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var characters = $"mc_{suffix}";
        var wallet = $"mw_{suffix}";
        await using var source = NpgsqlDataSource.Create(Eve.Data.PgConnection.ForTest(Environment.GetEnvironmentVariable("EVE_PG_URL")!));
        await PgCharacterStore.MigrateAsync(source, characters);
        await PgWalletStore.MigrateAsync(source, wallet);
        var wallets = new WalletTransactions(source, wallet);
        await using (var connection = await source.OpenConnectionAsync())
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await wallets.EnsureAsync(connection, transaction, Pilot);
            await transaction.CommitAsync();
        }
        try
        {
            var store = new LoginMilestoneStore(source, characters, wallets);
            await store.WriteAsync(Account, new LoginMilestoneStore.Progress(LoginMilestoneStore.DurationMs, true, false), 1);
            var timers = new LocalTimers();
            var service = (IService)new MilestoneMgrService(store, timers, () => 2);
            var session = new ClientSession { CharacterId = Pilot, UserId = Account };

            await service.CallAsync(new ServiceCall { Method = "ClaimRewards", Args = [new PyInt(MilestoneId)], Session = session });
            Assert.Equal(500_000m, await Isk(source, wallet));
            await service.CallAsync(new ServiceCall { Method = "ClaimRewards", Args = [new PyInt(MilestoneId)], Session = session });
            Assert.Equal(500_000m, await Isk(source, wallet));

            var restarted = (IService)new MilestoneMgrService(new LoginMilestoneStore(source, characters, wallets), new LocalTimers(), () => 3);
            await restarted.CallAsync(new ServiceCall { Method = "ClaimRewards", Args = [new PyInt(MilestoneId)], Session = session });
            Assert.Equal(500_000m, await Isk(source, wallet));
            Assert.True((await store.ReadAsync(Account)).Claimed);
        }
        finally
        {
            await using var cleanup = source.CreateCommand($"DROP SCHEMA IF EXISTS {characters} CASCADE; DROP SCHEMA IF EXISTS {wallet} CASCADE;");
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    private static async Task<decimal> Isk(NpgsqlDataSource source, string wallet)
    {
        await using var command = source.CreateCommand($"SELECT isk FROM {wallet}.balances WHERE owner_id = $1 AND account_key = 1000");
        command.Parameters.Add(new NpgsqlParameter { Value = Pilot });
        return (decimal)(await command.ExecuteScalarAsync() ?? 0m);
    }
}
