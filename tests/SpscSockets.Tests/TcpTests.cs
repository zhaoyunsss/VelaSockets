namespace SpscSockets.Tests;

public sealed class TcpTests
{
    [Theory]
    [InlineData(Loop)]
    [InlineData("::1")]
    public async Task EchoAndReadback(string address)
    {
        await using var server = new TcpServer(address, 0)
        {
            KeepAlive = true, KeepAliveTime = TimeSpan.FromSeconds(30),
            KeepAliveInterval = TimeSpan.FromSeconds(5), KeepAliveRetryCount = 3,
            NoDelay = true, Framing = TcpFraming.LengthPrefix
        };
        var ids = Queue<long>();
        server.OnAccept += e => e.Tag = "sensor";
        server.OnReceive += msg => { ids.Writer.TryWrite(msg.ConnectionId); msg.Reply(msg.Data); };
        server.Start();
        await using var client = new TcpClient(address, server.GetLocalAddress()!.Port)
        {
            NoDelay = true, Framing = TcpFraming.LengthPrefix
        };
        var messages = Queue<byte[]>();
        client.OnReceive += msg => messages.Writer.TryWrite(msg.Data.ToArray());
        await client.ConnectAsync();
        Assert.True(client.Send("你好"));
        long id = await ids.Next();
        Assert.Equal("你好"u8.ToArray(), await messages.Next());
        Assert.Equal("sensor", server.GetExtra(id));
        Assert.NotNull(server.GetConnection(id)!.Value.LastReceivedAt);
        var options = server.GetSocketOptions(id)!.Value;
        Assert.True(options.KeepAlive);
        Assert.True(options.NoDelay);
        Assert.Equal(30, options.KeepAliveTime!.Value.TotalSeconds);
        Assert.Equal(5, options.KeepAliveInterval!.Value.TotalSeconds);
        Assert.Equal(3, options.KeepAliveRetryCount);
        Assert.False(client.GetSocketOptions()!.Value.KeepAlive);
        Assert.True(client.Send(Array.Empty<byte>()));
        Assert.Empty(await messages.Next());
        await server.StopAsync().WaitAsync(Limit);
        await client.WaitAsync().WaitAsync(Limit);
        Assert.Equal(0, server.ConnectionCount);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(16)]
    [InlineData(256)]
    public async Task SplitAndCoalescedFrames(int readSize)
    {
        await using var server = new TcpServer(Loop, 0) { ReadBufferSize = readSize, Framing = TcpFraming.LengthPrefix };
        server.OnReceive += msg => msg.Reply(msg.Data);
        server.Start();
        using var socket = await Join(server);
        byte[] body = new byte[8_193];
        new Random(94).NextBytes(body);
        var wire = Frame("你好"u8.ToArray(), [], body, [0, 1, 255], "next"u8.ToArray());
        await socket.Write(wire);
        socket.Shutdown(SocketShutdown.Send);
        Assert.Equal(wire, await socket.Read(wire.Length));
        await Eventually(() => server.ConnectionCount == 0);
    }

    [Fact]
    public async Task TextEncodingIsPerReply()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbk = Encoding.GetEncoding(936);
        await using var server = new TcpServer(Loop, 0) { Framing = TcpFraming.LengthPrefix };
        server.OnReceive += msg =>
        {
            msg.Reply("收到");
            msg.Reply("收到", gbk);
            msg.Reply("收到");
        };
        server.Start();
        using var socket = await Join(server);
        await socket.Write(Frame([1]));
        var expected = Frame("收到"u8.ToArray(), gbk.GetBytes("收到"), "收到"u8.ToArray());
        Assert.Equal(expected, await socket.Read(expected.Length));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(32)]
    public async Task LinesPauseAndResumeEvenInsideSingleRead(int readSize)
    {
        await using var server = new TcpServer(Loop, 0) { Framing = TcpFraming.Lines, ReadBufferSize = readSize, MaxFrameBytes = 6 };
        var messages = Queue<string>();
        server.OnReceive += msg =>
        {
            if (msg.Text == "你好") server.PauseReceive(msg.ConnectionId);
            messages.Writer.TryWrite(msg.Text);
        };
        server.Start();
        using var socket = await Join(server);
        await socket.Write("你好\r\nOK\n\nNEXT\n"u8.ToArray());
        Assert.Equal("你好", await messages.Next());
        var id = Assert.Single(server.GetAllConnectionIds());
        Assert.True(server.GetConnection(id)!.Value.ReceivePaused);
        Assert.False(messages.Reader.TryPeek(out _));
        Assert.True(server.ResumeReceive(id));
        Assert.Equal("OK", await messages.Next());
        Assert.Equal("", await messages.Next());
        Assert.Equal("NEXT", await messages.Next());
        Assert.Throws<ArgumentException>(() => server.Send(id, "a\nb"));
        Assert.Throws<ArgumentException>(() => server.Send(id, "hi", Encoding.Unicode));
        Assert.True(server.Send(id, "ok"));
        Assert.Equal("ok\n"u8.ToArray(), await socket.Read(3));
        Assert.Equal(0, server.PendingBytes);
    }

    [Fact]
    public async Task FixedSizeReadsOnlyCompleteMessagesBeforeEOF()
    {
        await using var server = new TcpServer(Loop, 0) { Framing = TcpFraming.FixedSize(4) };
        var events = Queue<string>();
        server.OnReceive += msg => events.Writer.TryWrite(msg.Text);
        server.OnReceiveFailed += e => events.Writer.TryWrite(e.Kind.ToString());
        server.OnError += e => events.Writer.TryWrite("error");
        server.OnClose += e => events.Writer.TryWrite(e.Reason.ToString());
        server.Start();
        using var socket = await Join(server);
        await socket.Write("abcdefghxy"u8.ToArray());
        socket.Shutdown(SocketShutdown.Send);
        Assert.Equal("abcd", await events.Next());
        Assert.Equal("efgh", await events.Next());
        Assert.Equal("IncompleteFrame", await events.Next());
        Assert.Equal("error", await events.Next());
        Assert.Equal("ProtocolError", await events.Next());
        await server.StopAsync().WaitAsync(Limit);
        Assert.False(events.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BadFrameClosesOnlyOffender(bool length)
    {
        await using var server = new TcpServer(Loop, 0)
        {
            Framing = length ? TcpFraming.LengthPrefix : TcpFraming.Lines,
            MaxFrameBytes = 5
        };
        var errors = Queue<SocketFailure>();
        server.OnReceiveFailed += e => errors.Writer.TryWrite(e);
        server.OnReceive += msg => msg.Reply(msg.Data);
        server.Start();
        using var bad = await Join(server);
        using var good = await Join(server);
        await bad.Write(length ? new byte[] { 255, 255, 255, 255 } : "abcdef"u8.ToArray());
        Assert.Equal(FailureKind.TooLarge, (await errors.Next()).Kind);
        byte[] wire = length ? Frame([42]) : "yes\n"u8.ToArray();
        await good.Write(wire);
        Assert.Equal(wire, await good.Read(wire.Length));
    }

    [Fact]
    public async Task HalfFrameTimeoutAndIdleAreDifferent()
    {
        await using var server = new TcpServer(Loop, 0) { Framing = TcpFraming.Lines };
        server.Timeouts.Frame = TimeSpan.FromMilliseconds(150);
        server.Timeouts.ReceiveIdle = TimeSpan.FromMilliseconds(650);
        var failed = Queue<SocketFailure>();
        var closed = Queue<CloseInfo>();
        server.OnReceiveFailed += e => failed.Writer.TryWrite(e);
        server.OnClose += e => closed.Writer.TryWrite(e);
        server.Start();
        using var a = await Join(server);
        using var b = await Join(server);
        await a.Write("incomplete"u8.ToArray());
        var error = await failed.Next();
        Assert.Equal(FailureKind.FrameTimeout, error.Kind);
        Assert.Equal(a.LocalEndPoint, error.Remote);
        Assert.Equal(CloseReason.FrameTimeout, (await closed.Next()).Reason);
        Assert.Equal(CloseReason.IdleTimeout, (await closed.Next()).Reason);
        Assert.False(failed.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task AgentCanSendToOneOrAllAndReconnect()
    {
        await using var server = new TcpServer(Loop, 0) { Framing = TcpFraming.Lines };
        server.OnReceive += msg => msg.Reply(msg.Data);
        server.Start();
        var port = server.GetLocalAddress()!.Port;
        await using var agent = new TcpAgent { Framing = TcpFraming.Lines };
        var online = Queue<long>();
        var packets = Queue<(long, string, object?)>();
        var offline = Queue<long>();
        agent.OnConnect += e => online.Writer.TryWrite(e.ConnectionId);
        agent.OnReceive += msg => packets.Writer.TryWrite((msg.ConnectionId, msg.Text, msg.Tag));
        agent.OnClose += e => offline.Writer.TryWrite(e.ConnectionId);
        agent.Start();
        agent.Connect(Loop, port, out var first, tag: "A");
        var second = agent.Connect("localhost", port, tag: "B", bindAddress: Loop);
        Assert.Equal(new[] { first, second }, new[] { await online.Next(), await online.Next() }.Order());
        Assert.True(agent.Send(first, "one"));
        Assert.Equal((first, "one", "A"), await packets.Next());
        Assert.Equal(new SendAllResult(2, 0), agent.SendAll("all"));
        Assert.Equal("all", (await packets.Next()).Item2);
        Assert.Equal("all", (await packets.Next()).Item2);
        Assert.True(agent.Disconnect(first));
        Assert.Equal(first, await offline.Next());
        Assert.False(agent.Send(first, "old"));
        var next = agent.Connect(Loop, port);
        Assert.Equal(next, await online.Next());
        Assert.NotEqual(first, next);
        Assert.True(agent.Send(second, "still good"));
        Assert.Equal((second, "still good", "B"), await packets.Next());
    }

    [Fact]
    public async Task AgentConnectRefusedIsNotACloseEvent()
    {
        using var reserved = Tcp();
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var agent = new TcpAgent();
        var events = Queue<string>();
        agent.OnClose += _ => events.Writer.TryWrite("close");
        agent.OnError += e => events.Writer.TryWrite($"{e.ConnectionId}:{e.Operation}:{e.Host}:{e.TargetPort}:{e.Tag}");
        agent.Start();
        int port = ((IPEndPoint)reserved.LocalEndPoint!).Port;
        long id = agent.Connect(Loop, port, tag: "test-device");
        Assert.Equal($"{id}:Connect:{Loop}:{port}:test-device", await events.Next());
        await agent.StopAsync().WaitAsync(Limit);
        Assert.False(events.Reader.TryPeek(out _));
    }
}
