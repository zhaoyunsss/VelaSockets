namespace SpscSockets.Tests;

public sealed class PlatformTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SharingThePortDoesNotSubscribeOtherReceivers(bool server)
    {
        const string group = "239.251.47.24";
        await using var member = new UdpNode(0)
        {
            MulticastInterface = Loop, MulticastTtl = 0, ReuseAddressPolicy = ReuseAddressPolicy.ReuseAddress
        };
        var memberReads = Queue<string>();
        member.OnReceive += m => memberReads.Writer.TryWrite(m.Text);
        member.StartWithCast(CastMode.Multicast, group);
        int port = member.GetLocalAddress()!.Port;
        await using UdpComponent observer = server
            ? new UdpServer(port)
            : new UdpNode(port) { ReceivePacketInformation = false };
        var unrelated = Queue<string>();
        observer.ReuseAddressPolicy = ReuseAddressPolicy.ReuseAddress;
        observer.OnReceive += m => unrelated.Writer.TryWrite(m.Text);
        if (observer is UdpServer s) s.Start();
        else ((UdpNode)observer).Start();

        Assert.True(member.SendCast("member"));
        Assert.Equal("member", await memberReads.Next());
        // Once the member stops, only the observer can receive this unicast.
        // A spurious multicast delivery would be ahead of it in the queue.
        await member.StopAsync().WaitAsync(Limit);
        using var sender = Udp();
        sender.SendTo("unicast"u8, new IPEndPoint(IPAddress.Loopback, port));
        Assert.Equal("unicast", await unrelated.Next());
    }

    [Fact]
    public async Task IPv6MulticastMembershipIsKeyedByInterface()
    {
        const string group = "ff02::114";
        int loopback = System.Net.NetworkInformation.NetworkInterface.IPv6LoopbackInterfaceIndex;
        await using var node = new UdpNode("::", 0)
            { MulticastInterfaceIndex = loopback, MulticastTtl = 0 };
        node.Start();
        node.JoinGroup(group, loopback);
        node.JoinGroup(group, loopback);
        node.JoinGroup($"{group}%{loopback}");
        Assert.Throws<ArgumentException>(() => node.JoinGroup($"{group}%{loopback}", loopback + 1));
        var membership = Assert.Single(node.GetMemberships());
        Assert.Equal(loopback, membership.InterfaceIndex);
        Assert.Equal(IPAddress.Parse(group), membership.Group);
        node.LeaveGroup($"{group}%{loopback}");
        Assert.Empty(node.GetMemberships());
    }

    [Fact]
    public async Task FailedGroupStartupReleasesAlreadyBoundPort()
    {
        await using var node = new UdpNode(Loop, 0) { ReceivePacketInformation = false };
        node.Start();
        int port = node.GetLocalAddress()!.Port;
        await node.StopAsync().WaitAsync(Limit);
        node.Port = port;
        Assert.Throws<InvalidOperationException>(() =>
            node.StartWithCast(CastMode.Multicast, "239.251.47.22"));
        Assert.Null(node.GetLocalAddress());
        Assert.Equal(ServiceState.Stopped, node.State);
        Assert.Empty(node.GetMemberships());
        node.Start();
        Assert.Equal(port, node.GetLocalAddress()!.Port);
    }

    [Fact]
    public async Task ReusePortIsExplicitAndDistributesConnectionsOnLinux()
    {
        await using var first = new TcpServer(Loop, 0);
        if (!OperatingSystem.IsLinux())
        {
#pragma warning disable CA1416 // Explicit negative test for a platform-specific API.
            Assert.Throws<PlatformNotSupportedException>(() => first.ReusePort = true);
#pragma warning restore CA1416
            return;
        }

        first.ReusePort = true;
        var connections = Queue<int>();
        first.OnAccept += _ => connections.Writer.TryWrite(1);
        first.Start();
        Assert.True(first.GetSocketOptions()!.Value.ReusePort);
        await using var second = new TcpServer(Loop, first.GetLocalAddress()!.Port) { ReusePort = true };
        second.OnAccept += _ => connections.Writer.TryWrite(2);
        second.Start();
        var observed = new HashSet<int>();
        for (int i = 0; i < 48 && observed.Count != 2; i++)
        {
            using var caller = await Join(first);
            observed.Add(await connections.Next());
        }
        Assert.Equal(2, observed.Count);
    }

    [Fact]
    public async Task UdpPortDistributionByFlowOnLinux()
    {
        if (!OperatingSystem.IsLinux()) return;
        await using var a = new UdpNode(Loop, 0) { ReusePort = true };
        a.Start();
        var target = a.GetLocalAddress()!;
        await using var b = new UdpNode(Loop, target.Port) { ReusePort = true };
        b.Start();
        var received = Queue<(int, byte)>();
        a.OnReceive += msg => received.Writer.TryWrite((1, msg.Data[0]));
        b.OnReceive += msg => received.Writer.TryWrite((2, msg.Data[0]));
        var observed = new HashSet<int>();
        for (byte i = 0; i < 48 && observed.Count != 2; i++)
        {
            using var sender = Udp();
            sender.SendTo(new byte[] { i }, target);
            var (id, data) = await received.Next();
            Assert.Equal(i, data);
            observed.Add(id);
            sender.SendTo(new byte[] { i }, target);
            Assert.Equal((id, i), await received.Next());
        }
        Assert.Equal(2, observed.Count);
    }

    [Fact]
    public async Task TcpDualModeAcceptsV4AndV6()
    {
        await using var server = new TcpServer("::", 0) { DualMode = true };
        server.OnReceive += msg => msg.Reply(msg.Data);
        server.Start();
        int port = server.GetLocalAddress()!.Port;
        foreach (string ip in new[] { Loop, "::1" })
        {
            using var peer = Tcp(IPAddress.Parse(ip).AddressFamily);
            await peer.ConnectAsync(new IPEndPoint(IPAddress.Parse(ip), port)).WaitAsync(Limit);
            await peer.Write("hello"u8.ToArray());
            Assert.Equal("hello"u8.ToArray(), await peer.Read(5));
        }
    }

    [Fact]
    public async Task UdpDualModeCanReplyToV4AndV6()
    {
        await using var node = new UdpNode("::", 0) { DualMode = true };
        node.OnReceive += msg => msg.Reply(msg.Data);
        node.Start();
        int port = node.GetLocalAddress()!.Port;
        foreach (string ip in new[] { Loop, "::1" })
        {
            using var peer = Udp(IPAddress.Parse(ip).AddressFamily);
            peer.Connect(new IPEndPoint(IPAddress.Parse(ip), port));
            peer.Send("hello"u8);
            Memory<byte> data = new byte[32];
            int received = await peer.ReceiveAsync(data, SocketFlags.None).AsTask().WaitAsync(Limit);
            Assert.Equal("hello"u8.ToArray(), data[..received].ToArray());
        }
    }

    [Fact]
    public async Task SourcePortIsReservedBeforeAgentConnect()
    {
        using var reserved = Tcp();
        reserved.ExclusiveAddressUse = true;
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        // Unix TCP Bind enables SO_REUSEADDR for TIME_WAIT. A bound but
        // non-listening socket is not an exclusive reservation there.
        reserved.Listen();
        await using var agent = new TcpAgent();
        agent.Start();
        int port = ((IPEndPoint)reserved.LocalEndPoint!).Port;
        long id = -1;
        Assert.Throws<SocketException>(() => agent.Connect(Loop, port, out id, bindAddress: Loop, bindPort: port));
        Assert.Equal(0, id);
        Assert.Equal(0, agent.ConnectionCount);
    }

    [Fact]
    public async Task AddressSharingDoesNotOptIntoLinuxPortDistribution()
    {
        await using var first = new UdpNode(Loop, 0) { ReuseAddressPolicy = ReuseAddressPolicy.ReuseAddress };
        first.Start();
        var info = first.GetSocketOptions()!.Value;
        Assert.True(info.ReuseAddress);
        if (OperatingSystem.IsLinux()) Assert.False(info.ReusePort);
        await using var second = new UdpNode(Loop, first.GetLocalAddress()!.Port)
            { ReuseAddressPolicy = ReuseAddressPolicy.ReuseAddress };
        second.Start();
        Assert.True(second.HasStarted);
    }
}
