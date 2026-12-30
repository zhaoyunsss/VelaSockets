namespace VelaSockets.Tests;

public sealed class FanOutTests
{
    private sealed class CountingUtf8 : UTF8Encoding
    {
        internal int Calls;
        public override int GetBytes(ReadOnlySpan<char> chars, Span<byte> bytes)
        {
            Interlocked.Increment(ref Calls);
            return base.GetBytes(chars, bytes);
        }
    }

    [Theory]
    [InlineData(8)]
    [InlineData(20000)]
    public async Task SendAllEncodesOnceAndRefreshesMembership(int chars)
    {
        await using var server = new TcpServer(Loop, 0) { NoDelay = true, Framing = TcpFraming.LengthPrefix };
        server.SocketOptions.SendBufferSize = 4096;
        var ready = Queue<long>();
        var gone = Queue<long>();
        server.OnConnect += e => ready.Writer.TryWrite(e.ConnectionId);
        server.OnClose += e => gone.Writer.TryWrite(e.ConnectionId);
        server.Start();
        var encoding = new CountingUtf8();
        string message = new('汉', chars);
        byte[] wire = Frame(Encoding.UTF8.GetBytes(message));
        Assert.Equal(default, server.SendAll(message, encoding));
        using var a = await Join(server);
        long first = await ready.Next();
        using var b = await Join(server);
        await ready.Next();
        Assert.Equal(new SendAllResult(2, 0), server.SendAll(message, encoding));
        Assert.Equal(1, encoding.Calls);
        Assert.Equal(wire, await a.Read(wire.Length));
        Assert.Equal(wire, await b.Read(wire.Length));

        Assert.True(server.Disconnect(first));
        Assert.Equal(first, await gone.Next());
        Assert.Equal(new SendAllResult(1, 0), server.SendAll("B"u8));
        Assert.Equal(Frame("B"u8.ToArray()), await b.Read(5));

        using var c = await Join(server);
        Assert.NotEqual(first, await ready.Next());
        Assert.Equal(new SendAllResult(2, 0), server.SendAll(message, encoding));
        Assert.Equal(2, encoding.Calls);
        Assert.Equal(wire, await b.Read(wire.Length));
        Assert.Equal(wire, await c.Read(wire.Length));
        await server.StopAsync().WaitAsync(Limit);
        server.Start();
        Assert.Equal(default, server.SendAll("empty"));
    }

    [Fact]
    public async Task GroupTextRespectsLineValidationAndDoesNotContaminateNextSend()
    {
        await using var server = new TcpServer(Loop, 0) { Framing = TcpFraming.Lines };
        server.Start();
        using var a = await Join(server);
        using var b = await Join(server);
        await Eventually(() => server.ConnectionCount == 2);
        Assert.Throws<ArgumentException>(() => server.SendAll("not\na line"));
        Assert.Throws<ArgumentException>(() => server.SendAll("abc", Encoding.Unicode));
        Assert.Equal(new SendAllResult(2, 0), server.SendAll("正常"));
        byte[] line = "正常\n"u8.ToArray();
        Assert.Equal(line, await a.Read(line.Length));
        Assert.Equal(line, await b.Read(line.Length));
    }
}
