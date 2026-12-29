namespace SpscSockets.Tests;

public sealed class ApiTests
{
    [Fact]
    public async Task WelcomeAfterAdmissionAndStopInsideCallback()
    {
        await using var server = new TcpServer(Loop, 0);
        var events = Queue<string>();
        server.OnAccept += e => { events.Writer.TryWrite("accept"); e.Tag = "welcome"; };
        server.OnConnect += e => server.Send(e.ConnectionId, (string)e.Tag!);
        server.OnSend += e => events.Writer.TryWrite($"sent:{e.Bytes}");
        server.OnReceive += msg => { msg.Reply("ok"); server.Stop(); };
        server.OnClose += _ => events.Writer.TryWrite("close");
        server.OnShutdown += () => events.Writer.TryWrite("shutdown");
        server.Start();
        using var socket = await Join(server);
        Assert.Equal("welcome"u8.ToArray(), await socket.Read(7));
        Assert.Equal("accept", await events.Next());
        Assert.Equal("sent:7", await events.Next());
        socket.Send("?"u8);
        Assert.Equal("ok"u8.ToArray(), await socket.Read(2));
        await server.WaitAsync().WaitAsync(Limit);
        Assert.Equal("sent:2", await events.Next());
        Assert.Equal("close", await events.Next());
        Assert.Equal("shutdown", await events.Next());
    }

    [Fact]
    public async Task AcceptRejectionAndConnectionLimits()
    {
        await using var server = new TcpServer(Loop, 0);
        server.Limits.MaxConnections = 1;
        int attempts = 0;
        var errors = Queue<SocketFailure>();
        var ready = Queue<long>();
        var closed = Queue<long>();
        server.OnAccept += e => { if (++attempts == 1) e.Reject(); };
        server.OnConnect += e => ready.Writer.TryWrite(e.ConnectionId);
        server.OnClose += e => closed.Writer.TryWrite(e.ConnectionId);
        server.OnError += e => errors.Writer.TryWrite(e);
        server.Start();
        using var rejected = await Join(server);
        Memory<byte> read = new byte[16];
        Assert.Equal(0, await rejected.ReceiveAsync(read, SocketFlags.None).AsTask().WaitAsync(Limit));
        using var accepted = await Join(server);
        var id = await ready.Next();
        using var extra = await Join(server);
        Assert.Equal(FailureKind.ConnectionLimit, (await errors.Next()).Kind);
        Assert.True(server.Send(id, "hello"));
        Assert.Equal("hello"u8.ToArray(), await accepted.Read(5));
        await server.StopAsync().WaitAsync(Limit);
        Assert.Equal(id, await closed.Next());
        Assert.False(closed.Reader.TryPeek(out _));
    }

    [Fact]
    public async Task UdpZeroLengthAndSendOnly()
    {
        await using var rx = new UdpNode(Loop, 0);
        var received = Queue<int>();
        rx.OnReceive += msg => received.Writer.TryWrite(msg.Data.Length);
        rx.Start();
        await using var node = new UdpNode(Loop, 0) { SendOnly = true };
        var completed = Queue<SendInfo>();
        node.OnSend += sent => completed.Writer.TryWrite(sent);
        node.StartWithCast(CastMode.Multicast, "239.251.47.7");
        Assert.Empty(node.GetMemberships());
        Assert.Throws<InvalidOperationException>(() => node.JoinGroup("239.251.47.7"));
        var endpoint = rx.GetLocalAddress()!;
        Assert.True(node.Send(endpoint, Array.Empty<byte>()));
        Assert.Equal(0, (await completed.Next()).Bytes);
        Assert.Equal(0, await received.Next());
        await using var fixedTarget = new UdpClient(Loop, endpoint.Port) { SendOnly = true };
        fixedTarget.Connect();
        Assert.True(fixedTarget.Send(Array.Empty<byte>()));
        Assert.Equal(0, await received.Next());
        await node.StopAsync().WaitAsync(Limit);
        await fixedTarget.StopAsync().WaitAsync(Limit);
    }

    [Fact]
    public async Task BroadcastUsesExplicitLoopbackDestination()
    {
        await using var node = new UdpNode(Loop, 0);
        var sent = Signal<SendInfo>();
        node.OnSend += e => sent.TrySetResult(e);
        node.Start();
        // Windows can accept this loopback broadcast without reflecting it.
        await using var listener = new UdpNode(0);
        var received = Queue<string>();
        listener.OnReceive += m => received.Writer.TryWrite(m.Text);
        listener.Start();
        int port = listener.GetLocalAddress()!.Port;
        Assert.True(node.Broadcast("127.255.255.255", port, "test"));
        var info = await sent.Task.WaitAsync(Limit);
        Assert.Equal(4, info.Bytes);
        Assert.Equal($"127.255.255.255:{port}", info.Remote!.ToString());
        if (OperatingSystem.IsLinux()) Assert.Equal("test", await received.Next());
        await using var cast = UdpCast.Broadcast(port, "127.255.255.255");
        cast.SendOnly = true;
        cast.BindAddress = Loop;
        cast.Connect();
        Assert.True(cast.Send("cast"));
        await cast.WaitForSendIdleAsync().WaitAsync(Limit);
        if (OperatingSystem.IsLinux()) Assert.Equal("cast", await received.Next());
    }

    [Fact]
    public async Task UdpEndpointMutationDoesNotChangePendingTarget()
    {
        await using var receiver = new UdpNode(Loop, 0);
        var incoming = Queue<string>();
        receiver.OnReceive += msg => incoming.Writer.TryWrite(msg.Text);
        receiver.Start();
        await using var sender = new UdpNode(Loop, 0);
        var sent = Queue<SendInfo>();
        sender.OnSend += info =>
        {
            sent.Writer.TryWrite(info);
            if (info.Bytes == 1)
            {
                var target = receiver.GetLocalAddress()!;
                sender.Send(target, "second");
                target.Port = 1;
            }
        };
        sender.Start();
        var endpoint = receiver.GetLocalAddress()!;
        Assert.True(sender.Send(endpoint, "a"));
        var first = await sent.Next();
        var second = await sent.Next();
        Assert.Equal(endpoint, second.Remote);
        Assert.NotEqual(first.RequestId, second.RequestId);
        var values = new[] { await incoming.Next(), await incoming.Next() };
        Assert.Contains("a", values);
        Assert.Contains("second", values);
    }

    [Fact]
    public async Task ActiveReadCanBeStoppedWhilePaused()
    {
        await using var server = new TcpServer(Loop, 0);
        var ready = Signal<long>();
        server.OnConnect += e => ready.TrySetResult(e.ConnectionId);
        server.Start();
        using var socket = await Join(server);
        long id = await ready.Task.WaitAsync(Limit);
        Assert.True(server.PauseReceive(id));
        await socket.Write("queued"u8.ToArray());
        Assert.True(server.Disconnect(id));
        await server.StopAsync().WaitAsync(Limit);
        Assert.Equal(0, server.ConnectionCount);
    }

    [Fact]
    public async Task TcpAgentResetsAfterMisconfiguration()
    {
        await using var agent = new TcpAgent { KeepAlive = true };
        agent.Timeouts.Frame = TimeSpan.FromMilliseconds(500);
        Assert.Throws<InvalidOperationException>(agent.Start);
        agent.Framing = TcpFraming.Lines;
        agent.Start();
        Assert.Throws<ArgumentOutOfRangeException>(() => agent.Connect(Loop, 0));
        Assert.Throws<ArgumentException>(() => agent.Connect(Loop, 1, bindAddress: "::1"));
        Assert.Throws<InvalidOperationException>(() => agent.Timeouts.Connect = TimeSpan.FromSeconds(1));
        await agent.StopAsync().WaitAsync(Limit);
    }

    [Fact]
    public async Task InvalidConfigurationForRoleFailsLoudly()
    {
        await using var node = new UdpNode();
        Assert.Throws<InvalidOperationException>(() => node.Timeouts.Frame = TimeSpan.FromSeconds(1));
        Assert.Throws<InvalidOperationException>(() => node.Timeouts.Connect = TimeSpan.FromSeconds(1));
        Assert.Throws<InvalidOperationException>(() => node.Limits.MaxConnections = 100);
        Assert.Throws<InvalidOperationException>(() => node.SocketOptions.Backlog = 1);
    }
}
