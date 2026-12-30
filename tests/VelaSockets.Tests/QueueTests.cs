using System.Collections.Concurrent;

namespace VelaSockets.Tests;

public sealed class QueueTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BacklogAcrossBlockBoundariesHasOneResultPerSend(bool stopEarly)
    {
        const int segments = 45, bytes = 16 * 1024;
        using var listener = Tcp();
        listener.ReceiveBufferSize = 4096;
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        await using var client = new TcpClient(Loop, ((IPEndPoint)listener.LocalEndPoint!).Port) { NoDelay = true };
        client.SocketOptions.SendBufferSize = 4096;
        client.Timeouts.Close = TimeSpan.FromMilliseconds(stopEarly ? 180 : 4000);
        var queued = Signal<int>();
        var ids = new ConcurrentQueue<long>();
        int failed = 0;
        client.OnSendFailed += e => { ids.Enqueue(e.RequestId); Interlocked.Increment(ref failed); };
        client.OnSend += e =>
        {
            ids.Enqueue(e.RequestId);
            if (e.Bytes != 1) return;
            byte[] data = new byte[bytes];
            int accepted = 0;
            // Submitting from the completion callback creates a deterministic
            // backlog regardless of how fast the local TCP stack happens to be.
            for (int i = 1; i <= segments; i++)
            {
                data.AsSpan().Fill((byte)i);
                if (client.Send(data)) accepted++;
            }
            Array.Clear(data);
            queued.TrySetResult(accepted);
        };
        await client.ConnectAsync();
        using var sink = await listener.AcceptAsync();
        Assert.True(client.Send(new byte[] { 99 }));
        Assert.Equal(segments, await queued.Task.WaitAsync(Limit));
        if (!stopEarly)
        {
            byte[] wire = await sink.Read(1 + segments * bytes);
            Assert.Equal(99, wire[0]);
            for (int i = 0; i < segments; i++)
                Assert.False(wire.AsSpan(1 + i * bytes, bytes).ContainsAnyExcept((byte)(i + 1)));
            await client.WaitForSendIdleAsync().WaitAsync(Limit);
            Assert.Equal(0, failed);
        }
        await client.StopAsync().WaitAsync(Limit);
        Assert.Equal(segments + 1, ids.Count);
        Assert.Equal(segments + 1, ids.Distinct().Count());
        Assert.Equal(ids.Order(), ids);
        Assert.Equal(0, client.PendingBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReentrantQueueLimitCanRejectWithoutLosingAcceptedSends(bool limitByCount)
    {
        using var sink = Udp();
        sink.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var client = new UdpClient(Loop, ((IPEndPoint)sink.LocalEndPoint!).Port);
        if (limitByCount) client.Limits.MaxPendingSends = 1;
        else client.Limits.MaxTotalPendingBytes = 8;
        var sent = Queue<SendInfo>();
        var failed = Queue<SocketFailure>();
        var accepted = Queue<bool>();
        client.OnError += e => failed.Writer.TryWrite(e);
        client.OnSend += e =>
        {
            sent.Writer.TryWrite(e);
            if (e.Bytes != 1) return;
            accepted.Writer.TryWrite(client.Send(new byte[8]));
            accepted.Writer.TryWrite(client.Send(new byte[8]));
        };
        client.Connect();
        Assert.True(client.Send(new byte[1]));
        Assert.True(await accepted.Next());
        Assert.False(await accepted.Next());
        Assert.Equal(FailureKind.QueueFull, (await failed.Next()).Kind);
        Assert.Equal(1, (await sent.Next()).Bytes);
        Assert.Equal(8, (await sent.Next()).Bytes);
        await client.WaitForSendIdleAsync().WaitAsync(Limit);
        Assert.True(client.Send(new byte[8]));
        Assert.Equal(8, (await sent.Next()).Bytes);
        await client.StopAsync().WaitAsync(Limit);
        Assert.False(failed.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task SingleProducerCanReuseAggregateCredit()
    {
        // Make the kernel send buffer tiny to regularly force the asynchronous writer.
        await using var server = new TcpServer(Loop, 0);
        long received = 0;
        server.OnReceive += msg => Interlocked.Add(ref received, msg.Data.Length);
        server.Start();
        await using var client = new TcpClient(Loop, server.GetLocalAddress()!.Port) { NoDelay = true };
        client.SocketOptions.SendBufferSize = 8192;
        const int length = 8192;
        client.Limits.MaxPendingBytes = 8 * length;
        await client.ConnectAsync();
        byte[] data = new byte[length];
        for (int i = 0; i < 1000; i++)
        {
            if (client.PendingBytes > client.Limits.MaxPendingBytes - length)
                await client.WaitForSendIdleAsync().WaitAsync(Limit);
            Assert.True(client.Send(data));
        }
        await client.WaitForSendIdleAsync().WaitAsync(Limit);
        Assert.Equal(0, client.PendingBytes);
        await Eventually(() => Interlocked.Read(ref received) == 1000 * length);
    }

    [Fact]
    public async Task PendingSendsRespectOwnershipAndCancellationOfWait()
    {
        using var listener = Tcp();
        listener.ReceiveBufferSize = 4096;
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        await using var client = new TcpClient(Loop, ((IPEndPoint)listener.LocalEndPoint!).Port);
        client.SocketOptions.SendBufferSize = 4096;
        await client.ConnectAsync();
        using var sink = await listener.AcceptAsync();
        byte[] payload = new byte[256 * 1024];
        new Random(42).NextBytes(payload);
        var expected = (byte[])payload.Clone();
        Assert.True(client.Send(payload));
        Array.Clear(payload);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.WaitForSendIdleAsync(new CancellationToken(true)));
        Assert.Equal(expected, await sink.Read(expected.Length));
        await client.WaitForSendIdleAsync().WaitAsync(Limit);
    }

    [Fact]
    public async Task SlowPeerSendDeadlineHasOneTerminalEventPerRequest()
    {
        using var listener = Tcp();
        listener.ReceiveBufferSize = 4096;
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        await using var client = new TcpClient(Loop, ((IPEndPoint)listener.LocalEndPoint!).Port);
        client.SocketOptions.SendBufferSize = 4096;
        client.Timeouts.Send = TimeSpan.FromMilliseconds(200);
        var sent = new ConcurrentQueue<long>();
        var errors = new ConcurrentQueue<SocketFailure>();
        var close = Signal<CloseReason>();
        client.OnSend += e => sent.Enqueue(e.RequestId);
        client.OnSendFailed += errors.Enqueue;
        client.OnClose += e => close.TrySetResult(e.Reason);
        await client.ConnectAsync();
        using var sink = await listener.AcceptAsync();
        int accepted = 0;
        var payload = new byte[256 * 1024];
        while (accepted < 128 && client.Send(payload)) accepted++;
        Assert.Equal(CloseReason.SendTimeout, await close.Task.WaitAsync(Limit));
        await client.WaitAsync().WaitAsync(Limit);
        Assert.Equal(accepted, sent.Count + errors.Count);
        Assert.Equal(accepted, sent.Concat(errors.Select(e => e.RequestId)).Distinct().Count());
        Assert.Single(errors, e => e.Kind == FailureKind.SendTimeout);
        Assert.All(errors, e => Assert.Contains(e.Kind, new[] { FailureKind.SendTimeout, FailureKind.Canceled }));
    }
}
