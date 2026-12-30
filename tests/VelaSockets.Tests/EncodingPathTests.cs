namespace VelaSockets.Tests;

public sealed class EncodingPathTests
{
    private sealed class CountingUtf8 : UTF8Encoding
    {
        internal int Calls;
        internal int LineProbes;
        public override int GetBytes(ReadOnlySpan<char> chars, Span<byte> bytes)
        {
            // Lines checks that LF occupies one byte before encoding the body.
            if (chars.SequenceEqual("\n")) Interlocked.Increment(ref LineProbes);
            else Interlocked.Increment(ref Calls);
            return base.GetBytes(chars, bytes);
        }
    }

    private sealed class FailingUtf8 : UTF8Encoding
    {
        public override int GetBytes(ReadOnlySpan<char> chars, Span<byte> bytes) =>
            throw new EncoderFallbackException("Encoding failed after sizing.");
    }

    [Theory]
    [InlineData(FrameMode.LengthPrefix)]
    [InlineData(FrameMode.Lines)]
    [InlineData(FrameMode.Raw)]
    public async Task ExactWireAtSmallBufferBoundary(FrameMode mode)
    {
        using var listener = Tcp();
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        await using var client = new TcpClient(Loop, ((IPEndPoint)listener.LocalEndPoint!).Port)
        {
            NoDelay = true,
            Framing = mode switch
            {
                FrameMode.LengthPrefix => TcpFraming.LengthPrefix,
                FrameMode.Lines => TcpFraming.Lines,
                _ => TcpFraming.Raw
            }
        };
        var sent = Queue<SendInfo>();
        var failures = Queue<SocketFailure>();
        client.OnSend += info => sent.Writer.TryWrite(info);
        client.OnError += e => failures.Writer.TryWrite(e);
        await client.ConnectAsync();
        using var peer = await listener.AcceptAsync();
        var encoding = new CountingUtf8();
        int overhead = mode switch { FrameMode.LengthPrefix => 4, FrameMode.Lines => 1, _ => 0 };
        long order = 0;
        foreach (int total in new[] { overhead, 511, 512, 513, 1024, 64 })
        {
            string text = total == overhead ? "" : "汉😀" + new string('a', total - overhead - 7);
            var body = Encoding.UTF8.GetBytes(text);
            byte[] expected = mode switch
            {
                FrameMode.LengthPrefix => Frame(body),
                FrameMode.Lines => [.. body, (byte)'\n'],
                _ => body
            };
            Assert.Equal(total, expected.Length);
            foreach (bool binary in new[] { false, true })
            {
                Assert.True(binary ? client.Send(body) : client.Send(text, encoding));
                var completion = await sent.Next();
                Assert.Equal(++order, completion.RequestId);
                Assert.Equal(body.Length, completion.Bytes);
                Assert.Equal(expected, await peer.Read(expected.Length));
            }
        }
        Assert.Equal(6, encoding.Calls);
        Assert.Equal(mode == FrameMode.Lines ? 6 : 0, encoding.LineProbes);
        Assert.False(failures.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task EncodingExceptionRestoresSharedCreditAndNeverSendsPartialHeader()
    {
        await using var server = new TcpServer(Loop, 0) { Framing = TcpFraming.LengthPrefix };
        server.Limits.MaxTotalPendingBytes = 512;
        var connected = Signal<long>();
        var sent = Queue<SendInfo>();
        server.OnConnect += e => connected.TrySetResult(e.ConnectionId);
        server.OnSend += e => sent.Writer.TryWrite(e);
        server.Start();
        using var client = await Join(server);
        long id = await connected.Task.WaitAsync(Limit);
        string text = new('T', 508);
        Assert.Throws<EncoderFallbackException>(() => server.Send(id, text, new FailingUtf8()));
        Assert.Equal(0, server.PendingBytes);
        Assert.True(server.Send(id, text));
        Assert.Equal(Frame(Encoding.UTF8.GetBytes(text)), await client.Read(512));
        Assert.Equal(1, (await sent.Next()).RequestId);
        await server.WaitForSendIdleAsync(id).WaitAsync(Limit);
        Assert.Equal(0, server.PendingBytes);
    }

    [Fact]
    public async Task SlowReaderSeesEachEncodedFrameOnce()
    {
        using var listener = Tcp();
        listener.ReceiveBufferSize = 8192;
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen();
        await using var client = new TcpClient(Loop, ((IPEndPoint)listener.LocalEndPoint!).Port)
            { NoDelay = true, Framing = TcpFraming.LengthPrefix };
        client.SocketOptions.SendBufferSize = 4096;
        const int count = 768;
        var encoder = new CountingUtf8();
        var sent = Queue<SendInfo>();
        var errors = Queue<SocketFailure>();
        client.OnSend += e => sent.Writer.TryWrite(e);
        client.OnError += e => errors.Writer.TryWrite(e);
        await client.ConnectAsync();
        using var peer = await listener.AcceptAsync();
        byte[][] messages = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            string text = $"{i:D5}汉" + new string('x', 500);
            messages[i] = Encoding.UTF8.GetBytes(text);
            Assert.True(client.Send(text, encoder));
        }
        byte[] expected = Frame(messages);
        Assert.Equal(expected, await peer.Read(expected.Length));
        await client.WaitForSendIdleAsync().WaitAsync(Limit);
        Assert.Equal(count, encoder.Calls);
        for (int i = 0; i < count; i++)
        {
            var result = await sent.Next();
            Assert.Equal(i + 1, result.RequestId);
            Assert.Equal(508, result.Bytes);
        }
        Assert.False(errors.Reader.TryPeek(out _));
        Assert.False(sent.Reader.TryPeek(out _));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UdpTextNeverSplitsOrCombinesDatagrams(bool connected)
    {
        using var sink = Udp();
        sink.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var target = (IPEndPoint)sink.LocalEndPoint!;
        await using var node = new UdpNode(Loop, 0);
        await using var client = new UdpClient(Loop, target.Port);
        if (connected) client.Connect(); else node.Start();
        byte[] buffer = new byte[1024];
        var encoder = new CountingUtf8();
        foreach (int bytes in new[] { 0, 511, 512, 513, 16 })
        {
            string text = bytes == 0 ? "" : "汉" + new string('u', bytes - 3);
            Assert.True(connected ? client.Send(text, encoder) : node.Send(target, text, encoder));
            int received = await sink.ReceiveAsync(buffer.AsMemory(), SocketFlags.None).AsTask().WaitAsync(Limit);
            Assert.Equal(bytes, received);
            Assert.Equal(text, Encoding.UTF8.GetString(buffer, 0, received));
        }
        Assert.Equal(5, encoder.Calls);
    }
}
