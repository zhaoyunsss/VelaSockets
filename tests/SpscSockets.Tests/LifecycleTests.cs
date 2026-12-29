namespace SpscSockets.Tests;

public sealed class LifecycleTests
{
    [Fact]
    public async Task CrossComponentErrorsDoNotReenterAnActiveHandler()
    {
        await using var a = new UdpNode(Loop, 0) { MaxDatagramSize = 1 };
        await using var b = new UdpNode(Loop, 0) { MaxDatagramSize = 1 };
        a.Start();
        b.Start();
        int first = 0, second = 0;
        var target = a.GetLocalAddress()!;
        a.OnError += _ => { if (++first < 10) b.Send(target, "too long"); };
        b.OnError += _ => { if (++second < 10) a.Send(target, "too long"); };
        Assert.False(a.Send(target, "too long"));
        Assert.Equal((1, 1), (first, second));
        Assert.False(b.Send(target, "too long"));
        Assert.Equal((2, 2), (first, second));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConflictingBindThrowsAndCanRetry(bool tcp)
    {
        await using SocketComponent first = tcp ? new TcpServer(Loop, 0) : new UdpNode(Loop, 0);
        await using SocketComponent other = tcp ? new TcpServer(Loop, 0) : new UdpNode(Loop, 0);
        void Start(SocketComponent s)
        {
            if (s is TcpServer t) t.Start();
            else ((UdpNode)s).Start();
        }
        Start(first);
        var port = first is TcpServer listener ? listener.GetLocalAddress()!.Port : ((UdpNode)first).GetLocalAddress()!.Port;
        other.Port = port;
        int count = 0;
        other.OnClose += _ => count++;
        other.OnShutdown += () => count++;
        other.OnError += _ => count++;
        var error = Assert.Throws<SocketException>(() => Start(other));
        Assert.Contains(error.SocketErrorCode, new[] { SocketError.AddressAlreadyInUse, SocketError.AccessDenied });
        Assert.False(other.HasStarted);
        Assert.Equal(0, count);
        await first.StopAsync().WaitAsync(Limit);
        Start(other);
        Assert.True(other.HasStarted);
        Assert.Throws<InvalidOperationException>(() => other.Limits.MaxConnections++);
        Assert.Throws<InvalidOperationException>(() => Start(other));
        await other.StopAsync().WaitAsync(Limit);
        Assert.Equal(1, count);
        other.Port = 0;
    }

    [Fact]
    public async Task HandlersUnsubscribeFailAndStopFromCallback()
    {
        await using var node = new UdpNode(Loop, 0);
        var events = Queue<string>();
        node.OnError += ex => events.Writer.TryWrite(ex.Kind.ToString());
        node.OnError += _ => throw new InvalidOperationException();
        node.OnReceive += _ => throw new InvalidOperationException();
        void Once(ReceivedMessage msg)
        {
            node.OnReceive -= Once;
            msg.Handled = true;
            events.Writer.TryWrite("once");
        }
        node.OnReceive += Once;
        node.OnReceive += msg =>
        {
            node.Stop();
            events.Writer.TryWrite(msg.Text);
        };
        node.OnShutdown += () => events.Writer.TryWrite("end");
        node.Start();
        using var socket = Udp();
        socket.Connect(node.GetLocalAddress()!);
        socket.Send("one"u8);
        Assert.Equal("HandlerError", await events.Next());
        Assert.Equal("once", await events.Next());
        socket.Send("two"u8);
        Assert.Equal("HandlerError", await events.Next());
        Assert.Equal("two", await events.Next());
        await node.WaitAsync().WaitAsync(Limit);
        Assert.Equal("end", await events.Next());
        Assert.False(events.Reader.TryRead(out _));
    }

    [Fact]
    public async Task InvalidConfigurationDoesNotLeaveRunningState()
    {
        await using var server = new TcpServer(Loop, 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => server.KeepAliveTime = TimeSpan.FromMilliseconds(5));
        server.KeepAliveInterval = TimeSpan.FromSeconds(2);
        Assert.Throws<InvalidOperationException>(server.Start);
        Assert.Equal(ServiceState.Stopped, server.State);
        server.KeepAlive = true;
        server.Start();
        Assert.Throws<InvalidOperationException>(() => server.NoDelay = true);
        await server.StopAsync();
        server.Dispose();
        Assert.Throws<ObjectDisposedException>(server.Start);
    }

    [Fact]
    public async Task CancelBeforeDialReleasesComponent()
    {
        await using var client = new TcpClient(Loop, 5000);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ConnectAsync(new CancellationToken(true)));
        Assert.Equal(ServiceState.Stopped, client.State);
    }

    [Fact]
    public async Task ShutdownCannotOvertakeReentrantRefusalHandler()
    {
        await using var agent = new TcpAgent();
        var events = new List<string>();
        agent.OnError += e =>
        {
            events.Add("begin");
            agent.Send(999, "recursive error");
            agent.Stop();
            events.Add("end");
        };
        agent.OnShutdown += () => events.Add("shutdown");
        agent.Start();
        Assert.False(agent.Send(999, "missing"));
        await agent.WaitAsync().WaitAsync(Limit);
        Assert.Equal(new[] { "begin", "end", "shutdown" }, events);
    }
}
