using System.Globalization;
using System.Threading.Channels;
using Eve.Marshal;
using Eve.Scheduler;
using Eve.Services;
using Eve.Services.Core;

namespace Eve.Host.Tests;

public sealed class SubscriptionExpiryTests
{
    [Fact]
    public async Task A_flying_pilot_is_told_of_omega_expiry_before_dogma_refresh()
    {
        var now = DateTimeOffset.UnixEpoch.ToUnixTimeMilliseconds();
        var expiry = now + 1_000;
        var licenses = new OmegaLicenses(new Store(() => Py.FileTimeFromUnixMs(expiry)), () => now);
        var waits = Channel.CreateUnbounded<(TimeSpan Delay, TaskCompletionSource Release)>();
        using var timers = new LocalTimers(delay: (delay, token) =>
        {
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waits.Writer.TryWrite((delay, release));
            return release.Task.WaitAsync(token);
        });
        var updated = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sink = new Sink();
        var session = new ClientSession(sink);
        session.Set("userid", new PyInt(42));
        session.Set("charid", new PyInt(101));
        session.Set("solarsystemid", new PyInt(30_000_001));
        var watch = new SubscriptionExpiry(licenses, timers, (pilot, character) =>
        {
            Assert.Same(session, pilot);
            Assert.Equal(101, character);
            updated.SetResult([.. sink.Names]);
            return Task.CompletedTask;
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await watch.OnCharacterEnteredAsync(session, 101, timeout.Token);
        var first = await waits.Reader.ReadAsync(timeout.Token);
        Assert.Equal(TimeSpan.FromSeconds(1), first.Delay);

        // A wake for the old deadline must re-read the stored entitlement.
        now = expiry;
        expiry += 2_000;
        first.Release.SetResult();
        var next = await waits.Reader.ReadAsync(timeout.Token);
        Assert.Equal(TimeSpan.FromSeconds(2), next.Delay);
        Assert.Empty(sink.Names);

        now = expiry;
        next.Release.SetResult();
        Assert.Equal(["OnSubscriptionTimeUpdateServer", "OnSubscriptionChangedServer"], await updated.Task.WaitAsync(timeout.Token));
        Assert.Equal(0, session.GetInt(SubscriptionMgrService.AnnouncedCloneGradeKey));
    }

    private sealed class Store(Func<long> expiry) : IOmegaAccountStore
    {
        public string GetOmegaExpiry(long accountId) => expiry().ToString(CultureInfo.InvariantCulture);
    }

    private sealed class Sink : IPacketSink
    {
        public List<string> Names { get; } = [];
        public void Send(PyValue packet)
        {
            var notification = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(packet).Args);
            var destination = Assert.IsType<PyTuple>(Assert.IsType<PyObject>(notification.Items[2]).Args);
            Names.Add(Assert.IsType<PyStr>(destination.Items[1]).Value);
        }
    }
}
