using System.Collections.Concurrent;

namespace VelaSockets.Tests;

public sealed class ConcurrencyTests
{
    [Fact]
    public async Task ParallelSendsDoNotInterleaveOrRetainCallerArrays()
    {
        const int writers = 6, messages = 400, size = 512, total = writers * messages;
        await using var server = new TcpServer(Loop, 0) { Framing = TcpFraming.LengthPrefix };
        var accepted = Signal<long>();
        server.OnAccept += e => accepted.TrySetResult(e.ConnectionId);
        server.Limits.MaxPendingSends = total;
        var sent = new ConcurrentDictionary<long, int>();
        var failures = new ConcurrentQueue<SocketFailure>();
        server.OnSend += e => sent.AddOrUpdate(e.RequestId, 1, (_, n) => n + 1);
        server.OnError += failures.Enqueue;
        server.Start();
        using var socket = await Join(server);
        long id = await accepted.Task.WaitAsync(Limit);
        await Eventually(() => server.ConnectionCount == 1);

        var receive = socket.Read(total * (size + 4));
        var tasks = Enumerable.Range(0, writers).Select(w => Task.Run(() =>
        {
            byte[] array = new byte[size];
            for (int index = 0; index < messages; index++)
            {
                Array.Fill(array, (byte)(w + 1));
                BinaryPrimitives.WriteInt32LittleEndian(array, index);
                Assert.True(server.Send(id, array));
                Array.Fill(array, (byte)0xff);
            }
        }));
        await Task.WhenAll(tasks).WaitAsync(Limit);
        byte[] wire = await receive.WaitAsync(Limit);
        int[] expected = new int[writers];
        for (int offset = 0; offset < wire.Length; offset += size + 4)
        {
            Assert.Equal(size, BinaryPrimitives.ReadInt32BigEndian(wire.AsSpan(offset)));
            int writer = wire[offset + 8] - 1;
            Assert.InRange(writer, 0, writers - 1);
            Assert.Equal(expected[writer]++, BinaryPrimitives.ReadInt32LittleEndian(wire.AsSpan(offset + 4)));
            Assert.False(wire.AsSpan(offset + 8, size - 4).ContainsAnyExcept((byte)(writer + 1)));
        }
        await server.StopAsync().WaitAsync(Limit);
        Assert.Empty(failures);
        Assert.Equal(total, sent.Count);
        Assert.All(sent.Values, n => Assert.Equal(1, n));
        Assert.All(expected, n => Assert.Equal(messages, n));
    }

    [Fact]
    public async Task ReentrantSendHandlersDoNotRecurseOrDeadlock()
    {
        await using var server = new TcpServer(Loop, 0) { Framing = TcpFraming.FixedSize(1) };
        int count = 0;
        server.OnSend += e =>
        {
            if (++count < 1000) server.Send(e.ConnectionId, new byte[] { 77 });
        };
        server.OnReceive += msg => msg.Reply(msg.Data);
        server.Start();
        using var socket = await Join(server);
        socket.Send(new byte[] { 77 });
        Assert.False((await socket.Read(1000)).AsSpan().ContainsAnyExcept((byte)77));
        await server.StopAsync().WaitAsync(Limit);
        Assert.Equal(1000, count);
    }

    [Fact]
    public async Task SlowPeerGetsBoundedQueueAndAllResultsBeforeShutdown()
    {
        await using var server = new TcpServer(Loop, 0);
        server.SocketOptions.SendBufferSize = 4096;
        server.Limits.MaxPendingBytes = 512 * 1024;
        server.Timeouts.Close = TimeSpan.FromMilliseconds(150);
        int successful = 0, failed = 0, full = 0;
        var sequence = new ConcurrentQueue<string>();
        server.OnSend += e => Interlocked.Increment(ref successful);
        server.OnSendFailed += e => { Interlocked.Increment(ref failed); sequence.Enqueue("sendFailed"); };
        server.OnError += e => { if (e.Kind == FailureKind.QueueFull) Interlocked.Increment(ref full); };
        server.OnClose += e => sequence.Enqueue("close");
        server.OnShutdown += () => sequence.Enqueue("end");
        server.Start();
        using var peer = Tcp();
        peer.ReceiveBufferSize = 4096;
        await peer.ConnectAsync(server.GetLocalAddress()!);
        await Eventually(() => server.ConnectionCount == 1);
        var id = Assert.Single(server.GetAllConnectionIds());
        int accepted = 0;
        byte[] data = new byte[128 * 1024];
        while (accepted < 256 && server.Send(id, data))
        {
            accepted++;
            Assert.InRange(server.PendingBytes, 0L, server.Limits.MaxPendingBytes);
        }
        Assert.True(accepted is > 0 and < 256);
        Assert.Equal(1, full);
        await server.StopAsync().WaitAsync(Limit);
        Assert.Equal(accepted, successful + failed);
        Assert.Equal(new[] { "close", "end" }, sequence.TakeLast(2));
        Assert.Equal(0, server.PendingBytes);
    }

    [Fact]
    public async Task PausedTimeDoesNotCountAsIdle()
    {
        await using var server = new TcpServer(Loop, 0);
        server.Timeouts.ReceiveIdle = TimeSpan.FromMilliseconds(240);
        var paused = Signal<long>();
        server.OnReceive += msg =>
        {
            if (msg.Text == "p")
            {
                server.PauseReceive(msg.ConnectionId);
                paused.TrySetResult(msg.ConnectionId);
            }
            else msg.Reply(msg.Data);
        };
        server.Start();
        using var peer = await Join(server);
        peer.Send("p"u8);
        long id = await paused.Task.WaitAsync(Limit);
        await Task.Delay(380);
        await peer.Write("x"u8.ToArray());
        Assert.True(server.ResumeReceive(id));
        Assert.Equal("x"u8.ToArray(), await peer.Read(1));
    }

    [Fact]
    public async Task RepeatedStartStopAndConcurrentStopsAreIdempotent()
    {
        await using var server = new TcpServer(Loop, 0);
        int shutdown = 0, close = 0;
        server.OnClose += _ => Interlocked.Increment(ref close);
        server.OnShutdown += () => Interlocked.Increment(ref shutdown);
        for (int i = 1; i <= 20; i++)
        {
            server.Start();
            using var peer = await Join(server);
            await Eventually(() => server.ConnectionCount == 1);
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(server.StopAsync))).WaitAsync(Limit);
            Assert.Equal(i, shutdown);
            Assert.Equal(i, close);
            Assert.Equal(ServiceState.Stopped, server.State);
        }
    }
}
