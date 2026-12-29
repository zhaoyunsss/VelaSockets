namespace SpscSockets.Tests;

public sealed class AddressSnapshotTests
{
    // Replacing IPEndPoint.Address only tests the outer object. Old applications
    // can still change the existing IPv4 instance through this obsolete setter.
    private static void ChangeIp(IPAddress address)
    {
        if (address.AddressFamily == AddressFamily.InterNetworkV6) address.ScopeId = 17;
        else
        {
#pragma warning disable CS0618
            address.Address = IPAddress.Parse("127.0.0.2").Address;
#pragma warning restore CS0618
        }
    }

    [Theory]
    [InlineData(Loop)]
    [InlineData("::1")]
    public async Task TcpSnapshotsDoNotExposeTheConnectionAddress(string address)
    {
        await using var server = new TcpServer(address, 0);
        var ready = Queue<long>();
        server.OnConnect += e => ready.Writer.TryWrite(e.ConnectionId);
        server.Start();
        var expected = IPAddress.Parse(address);
        ChangeIp(server.GetLocalAddress()!.Address);
        Assert.Equal(expected, server.GetLocalAddress()!.Address);
        using var socket = await Join(server);
        long id = await ready.Next();
        var info = server.GetConnection(id)!.Value;
        ChangeIp(info.Remote!.Address);
        ChangeIp(info.Local.Address);
        Assert.Equal(socket.LocalEndPoint, server.GetRemoteAddress(id));
        Assert.Equal(expected, server.GetLocalAddress(id)!.Address);
    }

    [Fact]
    public async Task ChangingEventAddressCannotMoveUdpReplyOrSplitSession()
    {
        await using var server = new UdpServer(Loop, 0);
        var sessions = Queue<long>();
        server.OnAccept += e => ChangeIp(e.Remote.Address);
        server.OnConnect += e => ChangeIp(e.Remote!.Address);
        server.OnReceive += m => ChangeIp(m.Remote.Address);
        server.OnReceive += m =>
        {
            sessions.Writer.TryWrite(m.ConnectionId);
            m.Reply(m.Data);
        };
        server.Start();
        await using var client = new UdpClient(Loop, server.GetLocalAddress()!.Port) { BindAddress = Loop };
        var responses = Queue<string>();
        client.OnReceive += m => responses.Writer.TryWrite(m.Text);
        client.Connect();
        long first = 0;
        foreach (var body in new[] { "one", "two" })
        {
            Assert.True(client.Send(body));
            long id = await sessions.Next();
            if (first == 0) first = id;
            Assert.Equal(first, id);
            Assert.Equal(client.GetLocalAddress(), server.GetRemoteAddress(id));
            ChangeIp(server.GetRemoteAddress(id)!.Address);
            Assert.Equal(body, await responses.Next());
        }
        Assert.Single(server.GetAllConnectionIds());
        Assert.True(server.Disconnect(first));
        Assert.Empty(server.GetAllConnectionIds());
    }

    [Fact]
    public async Task GroupAndInterfaceSnapshotsCannotChangeMembership()
    {
        const string group = "239.251.47.25";
        await using var node = new UdpNode(0) { MulticastInterface = Loop, MulticastTtl = 0 };
        node.StartWithCast(CastMode.Multicast, group);
        var snapshot = Assert.Single(node.GetMemberships());
        ChangeIp(snapshot.Group);
        ChangeIp(snapshot.LocalAddress!);
        ChangeIp(node.GetCastAddress()!.Address);
        var current = Assert.Single(node.GetMemberships());
        Assert.Equal(IPAddress.Parse(group), current.Group);
        Assert.Equal(IPAddress.Loopback, current.LocalAddress);
        Assert.Equal(current.Group, node.GetCastAddress()!.Address);
        node.LeaveGroup(group);
        Assert.Empty(node.GetMemberships());
    }

    [Fact]
    public async Task QueuedTargetAndPacketDestinationRemainIndependent()
    {
        await using var node = new UdpNode(Loop, 0);
        var delivered = Queue<(string Text, IPAddress? Destination)>();
        var sent = Queue<SendInfo>();
        node.OnReceive += m => ChangeIp(m.Destination!);
        node.OnReceive += m => delivered.Writer.TryWrite((m.Text, m.Destination));
        node.OnSend += e =>
        {
            sent.Writer.TryWrite(e);
            ChangeIp(e.Remote!.Address);
            if (e.Bytes == 1)
            {
                var endpoint = node.GetLocalAddress()!;
                node.Send(endpoint, "two");
                ChangeIp(endpoint.Address);
            }
        };
        node.Start();
        var original = node.GetLocalAddress()!;
        Assert.True(node.Send(original, "1"));
        foreach (var text in new[] { "1", "two" })
        {
            Assert.Equal(original, (await sent.Next()).Remote);
            var packet = await delivered.Next();
            Assert.Equal(text, packet.Text);
            Assert.Equal(IPAddress.Loopback, packet.Destination);
        }
    }
}
