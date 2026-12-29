using System.Collections.Concurrent;

namespace SpscSockets.Tests;

public sealed class BatchTests
{
    [Theory]
    [InlineData(FrameMode.Raw)]
    [InlineData(FrameMode.Lines)]
    [InlineData(FrameMode.LengthPrefix)]
    public async Task BacklogKeepsFrameBoundariesAndCountsEachRequest(FrameMode mode)
    {
        var framing = mode switch
        {
            FrameMode.Raw => TcpFraming.Raw,
            FrameMode.Lines => TcpFraming.Lines,
            _ => TcpFraming.LengthPrefix
        };
        using var listener = Tcp();
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        await using var client = new TcpClient(Loop, ((IPEndPoint)listener.LocalEndPoint!).Port) { Framing = framing };
        var texts = Enumerable.Range(0, 117).Select(i => i % 9 == 0 ? "" : new string('甲', i % 12) + i).ToArray();
        var encoded = texts.Prepend("!").Select(Encoding.UTF8.GetBytes).ToArray();
        var wire = mode switch
        {
            FrameMode.Raw => encoded.SelectMany(b => b).ToArray(),
            FrameMode.Lines => encoded.SelectMany(b => b.Append((byte)'\n')).ToArray(),
            _ => Frame(encoded)
        };
        var sent = new ConcurrentQueue<SendInfo>();
        var errors = new ConcurrentQueue<SocketFailure>();
        var done = Signal<long>();
        client.Limits.MaxPendingSends = texts.Length;
        client.OnError += errors.Enqueue;
        client.OnSend += info =>
        {
            sent.Enqueue(info);
            if (info.RequestId != 1) return;
            try
            {
                for (int i = 0; i < texts.Length; i++)
                {
                    if (i == 7 && mode == FrameMode.Lines)
                    {
                        Assert.Throws<ArgumentException>(() => client.Send("bad\nline"));
                        Assert.Throws<ArgumentException>(() => client.Send("bad", Encoding.Unicode));
                    }
                    Assert.True(i % 2 == 0 ? client.Send(texts[i]) : client.Send(encoded[i + 1]));
                }
                Assert.False(client.Send("full"));
                done.TrySetResult(client.PendingBytes);
            }
            catch (Exception ex) { done.TrySetException(ex); }
        };
        await client.ConnectAsync();
        using var peer = await listener.AcceptAsync();
        Assert.True(client.Send("!"));
        int seed = mode switch { FrameMode.Raw => 1, FrameMode.Lines => 2, _ => 5 };
        Assert.Equal(wire.Length - seed, await done.Task.WaitAsync(Limit));
        Assert.Equal(wire, await peer.Read(wire.Length));
        await client.WaitForSendIdleAsync().WaitAsync(Limit);
        Assert.Equal(FailureKind.QueueFull, Assert.Single(errors).Kind);
        Assert.Equal(0, client.PendingBytes);
        Assert.Equal(encoded.Select(b => b.Length), sent.Select(s => s.Bytes));
        Assert.Equal(Enumerable.Range(1, encoded.Length).Select(i => (long)i), sent.Select(s => s.RequestId));
    }

    [Fact]
    public async Task ResetDuringBacklogReportsEveryAcceptedSendOnceBeforeClose()
    {
        using var listener = Tcp();
        listener.ReceiveBufferSize = 4096;
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        await using var client = new TcpClient(Loop, ((IPEndPoint)listener.LocalEndPoint!).Port);
        client.SocketOptions.SendBufferSize = 4096;
        var results = new ConcurrentQueue<long>();
        var queued = Signal<int>();
        int failures = 0;
        client.OnSend += s =>
        {
            results.Enqueue(s.RequestId);
            if (s.RequestId != 1) return;
            int count = 0;
            var bytes = new byte[16384];
            while (count < 100 && client.Send(bytes)) count++;
            queued.TrySetResult(count);
        };
        client.OnSendFailed += error =>
        {
            Interlocked.Increment(ref failures);
            results.Enqueue(error.RequestId);
        };
        client.OnClose += _ => results.Enqueue(-1);
        client.OnShutdown += () => results.Enqueue(-2);
        await client.ConnectAsync();
        using (var peer = await listener.AcceptAsync())
        {
            peer.LingerState = new LingerOption(true, 0);
            Assert.True(client.Send("!"));
            Assert.Equal(100, await queued.Task.WaitAsync(Limit));
            await peer.Read(1);
        }
        await client.WaitAsync().WaitAsync(Limit);
        Assert.True(failures > 0);
        Assert.Equal(Enumerable.Range(1, 101).Select(i => (long)i).Append(-1).Append(-2), results);
        Assert.Equal(0, client.PendingBytes);
    }
}
