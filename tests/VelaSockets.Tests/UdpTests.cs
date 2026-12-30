namespace VelaSockets.Tests;

public sealed class UdpTests
{
    [Theory]
    [InlineData(Loop)]
    [InlineData("::1")]
    public async Task ConnectedReceivePreservesZeroDatagramsAndCanRestart(string address)
    {
        var ip = IPAddress.Parse(address);
        using var source = Udp(ip.AddressFamily);
        source.Bind(new IPEndPoint(ip, 0));
        var remote = (IPEndPoint)source.LocalEndPoint!;
        await using var client = new UdpClient(address, remote.Port) { MaxDatagramSize = 32 };
        var payloads = Queue<(long Id, IPEndPoint Source, byte[] Body)>();
        var errors = Queue<SocketFailure>();
        var closed = Queue<long>();
        int stopped = 0;
        client.OnError += e => errors.Writer.TryWrite(e);
        client.OnClose += e => closed.Writer.TryWrite(e.ConnectionId);
        client.OnShutdown += () => Interlocked.Increment(ref stopped);
        client.OnReceive += m =>
        {
            payloads.Writer.TryWrite((m.ConnectionId, m.Remote, m.Data.ToArray()));
            if (m.Data.Length == 32) client.Stop();
        };
        long last = 0;
        for (int i = 0; i < 4; i++)
        {
            client.Connect();
            var target = client.GetLocalAddress()!;
            source.SendTo(Array.Empty<byte>(), target);
            var empty = await payloads.Next();
            Assert.True(empty.Id > last);
            Assert.Equal(remote, empty.Source);
            Assert.Empty(empty.Body);
            source.SendTo(new byte[512], target);
            var oversize = await errors.Next();
            Assert.Equal(FailureKind.TooLarge, oversize.Kind);
            Assert.True(oversize.WillContinue);
            Assert.Equal(remote, oversize.Remote);
            Assert.Equal(empty.Id, oversize.ConnectionId);
            var data = Enumerable.Repeat((byte)i, 32).ToArray();
            source.SendTo(data, target);
            var full = await payloads.Next();
            Assert.Equal(empty.Id, full.Id);
            Assert.Equal(data, full.Body);
            await client.WaitAsync().WaitAsync(Limit);
            Assert.Equal(full.Id, await closed.Next());
            Assert.Equal(i + 1, stopped);
            last = full.Id;
        }
        client.Connect();
        await client.StopAsync().WaitAsync(Limit);
        Assert.True(await closed.Next() > last);
        Assert.Equal(5, stopped);
        Assert.False(errors.Reader.TryPeek(out _));
    }

    [Theory]
    [InlineData(Loop, true)]
    [InlineData(Loop, false)]
    [InlineData("::1", true)]
    [InlineData("::1", false)]
    public async Task NodeClientRoundtrip(string address, bool packetInfo)
    {
        await using var node = new UdpNode(address, 0) { ReceivePacketInformation = packetInfo };
        var packets = Queue<(IPEndPoint, IPAddress?, int)>();
        var echo = Queue<string>();
        node.OnReceive += msg =>
        {
            packets.Writer.TryWrite((msg.Remote, msg.Destination, msg.InterfaceIndex));
            msg.Reply(msg.Data);
        };
        node.Start();
        await using var client = new UdpClient(address, node.GetLocalAddress()!.Port);
        client.OnReceive += msg => echo.Writer.TryWrite(msg.Text);
        client.Connect();
        Assert.True(client.Send("你好"));
        var (source, destination, index) = await packets.Next();
        Assert.Equal(client.GetLocalAddress(), source);
        if (packetInfo)
        {
            Assert.Equal(IPAddress.Parse(address), destination);
            Assert.True(index > 0);
        }
        else Assert.Null(destination);
        Assert.Equal("你好", await echo.Next());
        Assert.True(node.Send(source, "one"));
        Assert.Equal("one", await echo.Next());
        Assert.True(client.Send("next"));
        Assert.Equal("next", await echo.Next());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DatagramTruncationAndRecovery(bool info)
    {
        await using var node = new UdpNode(Loop, 0) { MaxDatagramSize = 16, ReceivePacketInformation = info };
        var events = Queue<string>();
        node.OnReceive += msg => events.Writer.TryWrite(msg.Data.Length.ToString());
        node.OnReceiveFailed += e => events.Writer.TryWrite($"{e.Kind}:{e.WillContinue}");
        node.Start();
        using var sender = Udp();
        sender.Connect(node.GetLocalAddress()!);
        foreach (int length in new[] { 0, 16, 17, 1200, 5 })
        {
            Assert.Equal(length, sender.Send(new byte[length]));
            Assert.Equal(length > 16 ? "TooLarge:True" : length.ToString(), await events.Next());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LargeDatagramDeliveredOrRejectedWhole(bool ipv6)
    {
        // On WSL, 127.0.0.1 can take a special path with a lower working MTU.
        // Bind both sides to a second IPv4 loopback or the IPv6 loopback.
        string address = ipv6 ? "::1" : OperatingSystem.IsLinux() ? "127.0.0.2" : Loop;
        await using var node = new UdpNode(address, 0) { MaxDatagramSize = 60000 };
        var events = Queue<string>();
        node.OnReceive += msg => events.Writer.TryWrite(msg.Data.Length.ToString());
        node.OnReceiveFailed += e => events.Writer.TryWrite(e.Kind.ToString());
        node.Start();
        var ip = IPAddress.Parse(address);
        using var sender = Udp(ip.AddressFamily);
        sender.Bind(new IPEndPoint(ip, 0));
        sender.Connect(node.GetLocalAddress()!);
        foreach (int length in new[] { 60000, 65507, 16 })
        {
            Assert.Equal(length, sender.Send(new byte[length]));
            Assert.Equal(length > 60000 ? "TooLarge" : length.ToString(), await events.Next());
        }
    }

    [Fact]
    public async Task ClientDiscardsOtherSourcesAndOversizedDatagrams()
    {
        using var sender = Udp();
        sender.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        using var other = Udp();
        await using var client = new UdpClient(Loop, ((IPEndPoint)sender.LocalEndPoint!).Port) { MaxDatagramSize = 8 };
        var events = Queue<string>();
        client.OnReceive += msg => events.Writer.TryWrite(msg.Text);
        client.OnReceiveFailed += e => events.Writer.TryWrite(e.Kind.ToString());
        client.Connect();
        var target = client.GetLocalAddress()!;
        other.SendTo("wrong"u8, target);
        sender.SendTo(new byte[1024], target);
        sender.SendTo("yes"u8, target);
        Assert.Equal("TooLarge", await events.Next());
        Assert.Equal("yes", await events.Next());
        Assert.False(client.Send(new byte[9]));
    }

    [Fact]
    public async Task ServerRejectAndSessionLifecycle()
    {
        await using var server = new UdpServer(Loop, 0);
        int attempts = 0;
        var events = Queue<string>();
        var ids = Queue<long>();
        server.OnAccept += e =>
        {
            if (++attempts == 1) e.Reject();
            e.Tag = "accepted";
            events.Writer.TryWrite("accept");
        };
        server.OnReceive += msg =>
        {
            events.Writer.TryWrite($"{msg.Tag}:{msg.Text}");
            ids.Writer.TryWrite(msg.ConnectionId);
            msg.Reply(msg.Data);
        };
        server.OnClose += e => events.Writer.TryWrite($"{e.ConnectionId}:{e.Reason}");
        server.Start();
        await using var a = new UdpClient(Loop, server.GetLocalAddress()!.Port);
        await using var b = new UdpClient(Loop, server.GetLocalAddress()!.Port);
        var one = Queue<string>();
        var two = Queue<string>();
        a.OnReceive += msg => one.Writer.TryWrite(msg.Text);
        b.OnReceive += msg => two.Writer.TryWrite(msg.Text);
        a.Connect();
        b.Connect();
        Assert.True(a.Send("reject"));
        Assert.Equal("accept", await events.Next());
        Assert.True(a.Send("A"));
        Assert.Equal("accept", await events.Next());
        Assert.Equal("accepted:A", await events.Next());
        long id = await ids.Next();
        Assert.Equal("A", await one.Next());
        Assert.True(b.Send("B"));
        Assert.Equal("accept", await events.Next());
        Assert.Equal("accepted:B", await events.Next());
        Assert.NotEqual(id, await ids.Next());
        Assert.Equal("B", await two.Next());
        Assert.Equal(new SendAllResult(2, 0), server.SendAll("all"));
        Assert.Equal("all", await one.Next());
        Assert.Equal("all", await two.Next());
        Assert.True(server.Disconnect(id));
        Assert.Equal($"{id}:Disconnected", await events.Next());
        Assert.False(server.Send(id, "gone"));
        Assert.True(a.Send("again"));
        Assert.NotEqual(id, await ids.Next());
        Assert.Equal(2, server.ConnectionCount);
        Assert.Equal("again", await one.Next());
        Assert.Equal(new SendAllResult(2, 0), server.SendAll("重连"));
        Assert.Equal("重连", await one.Next());
        Assert.Equal("重连", await two.Next());
    }

    [Fact]
    public async Task SessionIdleCloseAndNewId()
    {
        await using var server = new UdpServer(Loop, 0);
        server.Timeouts.ReceiveIdle = TimeSpan.FromMilliseconds(90);
        var online = Queue<long>();
        var closed = Queue<CloseInfo>();
        server.OnReceive += m => online.Writer.TryWrite(m.ConnectionId);
        server.OnClose += c => closed.Writer.TryWrite(c);
        server.Start();
        using var socket = Udp();
        socket.Connect(server.GetLocalAddress()!);
        socket.Send(Array.Empty<byte>());
        var id = await online.Next();
        var info = await closed.Next();
        Assert.Equal(CloseReason.IdleTimeout, info.Reason);
        Assert.Equal(id, info.ConnectionId);
        socket.Send("again"u8);
        Assert.NotEqual(id, await online.Next());
    }

    [Fact]
    public async Task MulticastSamePortIsolationAndLeave()
    {
        const string a = "239.251.47.11", b = "239.251.47.12";
        await using var first = new UdpNode(0)
        {
            MulticastInterface = Loop, MulticastTtl = 0, ReuseAddressPolicy = ReuseAddressPolicy.ReuseAddress
        };
        var left = Queue<string>();
        first.OnReceive += msg => left.Writer.TryWrite($"{msg.Destination}:{msg.Text}");
        first.StartWithCast(CastMode.Multicast, a);
        int port = first.GetLocalAddress()!.Port;
        await using var second = UdpCast.Multicast(b, port);
        second.ReuseAddressPolicy = ReuseAddressPolicy.ReuseAddress;
        second.MulticastInterface = Loop;
        second.MulticastTtl = 0;
        var right = Queue<string>();
        second.OnReceive += msg => right.Writer.TryWrite($"{msg.Destination}:{msg.Text}");
        second.Connect();
        Assert.Equal(new IPEndPoint(IPAddress.Parse(a), port), first.GetCastAddress());
        Assert.True(first.SendCast("one"));
        Assert.Equal($"{a}:one", await left.Next());
        Assert.True(first.Multicast(b, port, "two"));
        Assert.Equal($"{b}:two", await right.Next());
        Assert.True(first.SendCast("three"));
        Assert.Equal($"{a}:three", await left.Next());
        first.JoinGroup(b);
        Assert.Equal(2, first.GetMemberships().Length);
        Assert.True(first.Multicast(b, port, "both"));
        Assert.Equal($"{b}:both", await left.Next());
        Assert.Equal($"{b}:both", await right.Next());
        first.LeaveGroup(b);
        Assert.Single(first.GetMemberships());
        Assert.True(first.Multicast(b, port, "other"));
        Assert.Equal($"{b}:other", await right.Next());
        Assert.True(first.SendCast("last"));
        Assert.Equal($"{a}:last", await left.Next());
    }

    [Fact]
    public async Task FixedCastCanSendWithoutJoiningAndRepliesAreUnicast()
    {
        const string group = "239.251.47.13";
        await using var receiver = new UdpNode(0) { MulticastInterface = Loop, MulticastTtl = 0 };
        receiver.OnReceive += msg => msg.Reply("reply");
        receiver.StartWithCast(CastMode.Multicast, group);
        int port = receiver.GetLocalAddress()!.Port;
        await using var sender = UdpCast.Multicast(group, port);
        sender.SendOnly = true;
        sender.MulticastInterface = Loop;
        sender.MulticastTtl = 0;
        var sent = Signal<SendInfo>();
        sender.OnSend += e => sent.TrySetResult(e);
        sender.Connect();
        Assert.Empty(sender.GetMemberships());
        Assert.True(sender.Send("request"));
        Assert.Equal(7, (await sent.Task.WaitAsync(Limit)).Bytes);
        await using var node = new UdpNode(Loop, 0) { MulticastInterface = Loop, MulticastTtl = 0 };
        var incoming = Signal<(string, IPAddress?)>();
        node.OnReceive += msg => incoming.TrySetResult((msg.Text, msg.Destination));
        node.Start();
        Assert.True(node.Multicast(group, port, "ping"));
        Assert.Equal(("reply", IPAddress.Loopback), await incoming.Task.WaitAsync(Limit));
    }

    [Fact]
    public async Task IPv6BroadcastAndBadMembershipFailExplicitly()
    {
        await using var node = new UdpNode("::1", 0);
        node.Start();
        Assert.Throws<NotSupportedException>(() => node.Broadcast(9000, "test"));
        Assert.Throws<ArgumentException>(() => node.JoinGroup(Loop));
        Assert.Empty(node.GetMemberships());
    }
}
