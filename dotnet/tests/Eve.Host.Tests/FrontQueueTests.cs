using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Channels;
using Eve.Host;
using Eve.Identity;
using Eve.Macho;
using Eve.Marshal;
using Eve.Services;

namespace Eve.Host.Tests;

public class FrontQueueTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owner_loss_cancels_and_drains_the_host_with_or_without_operators(bool operators)
    {
        using var cancellation = new CancellationTokenSource();
        var serving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellation.Token.Register(() => serving.TrySetResult());
        var loss = Task.FromResult<Exception>(new TimeoutException());
        Task? console = operators ? Task.Delay(System.Threading.Timeout.Infinite, cancellation.Token) : null;
        Task<int>? requested = operators ? new TaskCompletionSource<int>().Task : null;
        var result = await HostRuntime.WaitForStopAsync(serving.Task, console, requested, loss, cancellation).WaitAsync(Timeout);
        Assert.Equal(1, result);
        Assert.True(cancellation.IsCancellationRequested);
        Assert.True(serving.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Owner_loss_takes_precedence_over_a_simultaneous_requested_restart()
    {
        using var cancellation = new CancellationTokenSource();
        var serving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = cancellation.Token.Register(() => serving.TrySetResult());
        var requested = Task.FromResult(75);
        var loss = Task.FromResult<Exception>(new TimeoutException());
        var drained = false;
        var result = await HostRuntime.WaitForStopAsync(serving.Task, null, requested, loss, cancellation,
            () => { drained = true; return Task.CompletedTask; }).WaitAsync(Timeout);
        Assert.Equal(1, result);
        Assert.False(drained);
    }

    [Fact]
    public async Task Cancellation_flushes_shutdown_reason_before_front_drain()
    {
        var opened = Channel.CreateUnbounded<long>();
        var stream = new ScriptedStream();
        var server = new HostServer(new HostOptions
            { MaxQueuedOutboundPacketsPerConnection = 2, SessionOpened = session => opened.Writer.TryWrite(session.SessionId) },
            new PacketDispatcher(new ServiceRegistry(), () => 0),
            new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true }), () => Array.Empty<byte>());
        using var frontStop = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        var front = server.RunAsync(stream, frontStop.Token);
        static async ValueTask<Socket> NoAccept(CancellationToken token)
        {
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            throw new InvalidOperationException();
        }
        try
        {
            stream.Feed(new Hello(HostCodec.ProtocolVersion, 1));
            Assert.True(await stream.Written.WaitAsync(Timeout));
            for (ulong id = 1; id <= 5; id++)
            {
                stream.Feed(Open(id));
                Assert.Equal((long)id, await opened.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
                Assert.True(await stream.Written.WaitAsync(Timeout));
            }
            stream.BlockWrites = true;
            var serving = server.ServeAsync(NoAccept, stop.Token);
            stop.Cancel();
            await stream.Blocked.Task.WaitAsync(Timeout);
            Assert.False(serving.IsCompleted);
            stream.Unblock.TrySetResult();
            await serving.WaitAsync(Timeout);
            var frames = new List<HostMessage>();
            foreach (var bytes in stream.Writes)
            {
                var offset = 0;
                while (offset < bytes.Length)
                {
                    var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
                    frames.Add(HostCodec.Decode(bytes.AsMemory(offset + 4, length)));
                    offset += 4 + length;
                }
            }
            for (ulong id = 1; id <= 5; id++)
                Assert.Single(frames, frame => frame is Disconnect disconnect && disconnect.SessionId == id && disconnect.Reason == "ACL_SHUTTINGDOWN");
        }
        finally
        {
            stop.Cancel();
            frontStop.Cancel();
            await front.WaitAsync(Timeout);
        }
    }

    [Fact]
    public async Task Saturated_front_disconnects_when_its_disconnect_frame_cannot_be_queued()
    {
        var opened = Channel.CreateUnbounded<ClientSession>();
        var stream = new ScriptedStream();
        var options = new HostOptions
        {
            MaxQueuedOutboundPacketsPerConnection = 2,
            SessionOpened = session => opened.Writer.TryWrite(session),
        };
        await using var connection = Create(stream, options);
        using var stop = new CancellationTokenSource();
        var running = connection.RunAsync(stop.Token);
        try
        {
            stream.Feed(new Hello(HostCodec.ProtocolVersion, 1));
            Assert.True(await stream.Written.WaitAsync(Timeout));
            stream.BlockWrites = true;
            stream.Feed(Open(1));
            var first = await opened.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            await stream.Blocked.Task.WaitAsync(Timeout);
            stream.Feed(Open(2));
            var second = await opened.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            for (var i = 0; i < 20; i++)
            {
                first.Send(new PyInt(i));
                second.Send(new PyInt(i));
            }
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await running.WaitAsync(Timeout));
        }
        finally
        {
            stop.Cancel();
            try { await running; } catch (OperationCanceledException) { }
        }
    }

    [Fact]
    public async Task Normal_session_closes_do_not_retain_keyed_outbound_budgets()
    {
        var opened = Channel.CreateUnbounded<ClientSession>();
        var closed = Channel.CreateUnbounded<long>();
        var stream = new ScriptedStream();
        var options = new HostOptions
        {
            SessionOpened = session => opened.Writer.TryWrite(session),
            SessionClosedAsync = session => { closed.Writer.TryWrite(session.SessionId); return Task.CompletedTask; },
        };
        await using var connection = Create(stream, options);
        using var stop = new CancellationTokenSource();
        var running = connection.RunAsync(stop.Token);
        try
        {
            stream.Feed(new Hello(HostCodec.ProtocolVersion, 1));
            Assert.True(await stream.Written.WaitAsync(Timeout));
            for (ulong id = 1; id <= 100; id++)
            {
                stream.Feed(Open(id));
                await opened.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
                Assert.True(await stream.Written.WaitAsync(Timeout));
                stream.Feed(new SessionClose(id));
                Assert.Equal((long)id, await closed.Reader.ReadAsync().AsTask().WaitAsync(Timeout));
            }
            var oldTable = typeof(FrontConnection).GetField("_sessionQueueBudgets", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(connection) as IDictionary;
            Assert.True(oldTable is null || oldTable.Count == 0);
        }
        finally
        {
            stop.Cancel();
            try { await running; } catch (OperationCanceledException) { }
        }
    }

    private static SessionOpen Open(ulong id) => new(id, id + 100, (uint)id, 0, "127.0.0.1", "EN", "GB");

    private static FrontConnection Create(Stream stream, HostOptions options) => new(
        stream, options, new PacketDispatcher(new ServiceRegistry(), () => 0),
        new InMemoryAccountDirectory(new AccountOptions { AutoCreate = true }),
        () => Array.Empty<byte>(), new LoginAttemptLimiter());

    private sealed class ScriptedStream : Stream
    {
        private readonly Channel<byte[]> _input = Channel.CreateUnbounded<byte[]>();
        private byte[]? _current;
        private int _offset;
        public readonly SemaphoreSlim Written = new(0);
        public readonly TaskCompletionSource Blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Unblock = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly ConcurrentQueue<byte[]> Writes = new();
        public volatile bool BlockWrites;
        public void Feed(HostMessage message) => _input.Writer.TryWrite(HostCodec.Encode(message));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_current is null || _offset == _current.Length)
            {
                _current = await _input.Reader.ReadAsync(cancellationToken);
                _offset = 0;
            }
            var count = Math.Min(buffer.Length, _current.Length - _offset);
            _current.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (BlockWrites)
            {
                Blocked.TrySetResult();
                await Unblock.Task.WaitAsync(cancellationToken);
            }
            Writes.Enqueue(buffer.ToArray());
            Written.Release();
        }
    }
}
