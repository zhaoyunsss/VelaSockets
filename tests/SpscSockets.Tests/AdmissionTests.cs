using System.Collections.Concurrent;

namespace SpscSockets.Tests;

public sealed class AdmissionTests
{
    [Fact]
    public async Task SlowApprovalDoesNotHoldOtherAcceptsOrFreeItsReservedSlot()
    {
        using var release = new ManualResetEventSlim();
        await using var server = new TcpServer(Loop, 0);
        server.SocketOptions.AcceptConcurrency = 2;
        server.Limits.MaxConnections = 2;
        var first = Signal<long>();
        var connected = Queue<long>();
        var errors = Queue<SocketFailure>();
        var closed = new ConcurrentBag<long>();
        server.OnAccept += e =>
        {
            if (first.TrySetResult(e.ConnectionId) && !release.Wait(Limit))
                throw new TimeoutException("Stalled approval.");
        };
        server.OnConnect += e => connected.Writer.TryWrite(e.ConnectionId);
        server.OnError += f => errors.Writer.TryWrite(f);
        server.OnClose += e => closed.Add(e.ConnectionId);
        server.Start();
        using var one = await Join(server);
        long id = await first.Task.WaitAsync(Limit);
        try
        {
            using var two = await Join(server);
            long other = await connected.Next();
            Assert.NotEqual(id, other);
            using var excess = await Join(server);
            Assert.Equal(FailureKind.ConnectionLimit, (await errors.Next()).Kind);
            Assert.Equal(1, server.ConnectionCount);
            release.Set();
            Assert.Equal(id, await connected.Next());
            Assert.Equal(2, server.ConnectionCount);
            await server.StopAsync().WaitAsync(Limit);
            Assert.Equal(new[] { id, other }.Order(), closed.Order());
            Assert.False(errors.Reader.TryRead(out _));
        }
        finally { release.Set(); }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task BurstHonorsLimitsAndDrainsAllAcceptsBeforeRebinding(int parallel)
    {
        const int count = 32, cap = 5;
        await using var server = new TcpServer(Loop, 0);
        server.SocketOptions.AcceptConcurrency = parallel;
        server.Limits.MaxConnections = cap;
        var outcomes = Queue<string>();
        int closed = 0;
        server.OnConnect += _ => outcomes.Writer.TryWrite("ok");
        server.OnError += e => outcomes.Writer.TryWrite(e.Kind.ToString());
        server.OnClose += _ => Interlocked.Increment(ref closed);
        server.Start();
        int port = server.GetLocalAddress()!.Port;
        var sockets = Enumerable.Range(0, count).Select(_ => Tcp()).ToArray();
        try
        {
            var address = server.GetLocalAddress()!;
            await Task.WhenAll(sockets.Select(s => s.ConnectAsync(address))).WaitAsync(Limit);
            int successes = 0;
            for (int i = 0; i < count; i++)
            {
                string result = await outcomes.Next();
                if (result == "ok") successes++;
                else Assert.Equal("ConnectionLimit", result);
            }
            Assert.Equal(cap, successes);
            Assert.Equal(cap, server.ConnectionCount);
            await server.StopAsync().WaitAsync(Limit);
            Assert.Equal(cap, closed);
            Assert.Equal(0, server.ConnectionCount);
            Assert.Null(server.GetLocalAddress());
        }
        finally { foreach (var socket in sockets) socket.Dispose(); }

        // Reuse the same component without assuming that the OS immediately
        // permits an exclusive listener on a port with closing TCP connections.
        server.Start();
        Assert.True(port > 0);
        using var next = await Join(server);
        Assert.Equal("ok", await outcomes.Next());
        await server.StopAsync().WaitAsync(Limit);
        Assert.Equal(cap + 1, closed);
    }

    [Fact]
    public async Task AcceptSettingsAreValidatedAndFrozenPerRun()
    {
        await using var server = new TcpServer(Loop, 0);
        Assert.Equal(16, server.SocketOptions.AcceptConcurrency);
        Assert.Throws<ArgumentOutOfRangeException>(() => server.SocketOptions.AcceptConcurrency = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => server.SocketOptions.AcceptConcurrency = 257);
        await using var client = new TcpClient();
        Assert.Throws<InvalidOperationException>(() => client.SocketOptions.AcceptConcurrency = 1);
        for (int i = 1; i <= 12; i++)
        {
            server.SocketOptions.AcceptConcurrency = i;
            server.Start();
            Assert.Throws<InvalidOperationException>(() => server.SocketOptions.AcceptConcurrency++);
            await server.StopAsync().WaitAsync(Limit);
        }
    }
}
