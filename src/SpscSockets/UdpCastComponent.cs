namespace SpscSockets;

/// <summary>多播出接口、传播范围与入组状态。IPv4 用本地 IP，IPv6 用接口号。</summary>
public abstract class UdpCastComponent : UdpComponent
{
    private readonly object _groupGate = new();
    private readonly HashSet<MulticastMembership> _memberships = [];
    private volatile IPAddress[] _joined = [];
    private int _ttl = 1, _interfaceIndex;
    private bool _loop = true;
    private bool _sendOnly;
    private string? _interface;
    private protected UdpCastComponent() { }
    /// <summary>只发不收。跳过接收循环及自动入组，适合单向推送数据的程序。</summary>
    public bool SendOnly { get => _sendOnly; set => Set(ref _sendOnly, value); }
    private protected override bool IsSendOnly => _sendOnly;

    /// <summary>IPv4 多播出口的本机 IP，也用作未指定网卡时的默认入组接口。</summary>
    public string? MulticastInterface { get => _interface; set => Set(ref _interface, value); }
    /// <summary>IPv6 多播网卡索引。0 表示由系统选择。</summary>
    public int MulticastInterfaceIndex
    {
        get => _interfaceIndex;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            Set(ref _interfaceIndex, value);
        }
    }

    /// <summary>IPv4 TTL 或 IPv6 跳数上限，范围 0 到 255，默认 1。</summary>
    public int MulticastTtl
    {
        get => _ttl;
        set
        {
            if (value is < 0 or > 255) throw new ArgumentOutOfRangeException(nameof(value));
            Set(ref _ttl, value);
        }
    }

    /// <summary>是否启用多播本地回环，默认开启。</summary>
    public bool MulticastLoopback { get => _loop; set => Set(ref _loop, value); }
    /// <summary>复制已成功加入的组和接口信息。</summary>
    public MulticastMembership[] GetMemberships()
    {
        lock (_groupGate)
            return _memberships.Select(x =>
                new MulticastMembership(CopyAddress(x.Group), CopyAddress(x.LocalAddress), x.InterfaceIndex)).ToArray();
    }

    internal virtual bool PacketInfo => true;
    internal bool Joined(IPAddress destination)
    {
        Span<byte> groupBytes = stackalloc byte[16];
        Span<byte> destinationBytes = stackalloc byte[16];
        foreach (var group in _joined)
            if (group.Equals(destination) || (group.IsIPv6Multicast && destination.IsIPv6Multicast &&
                group.TryWriteBytes(groupBytes, out _) && destination.TryWriteBytes(destinationBytes, out _) &&
                groupBytes.SequenceEqual(destinationBytes)))
                return true;
        return false;
    }

    internal void ConfigureCast(Socket socket, CastMode? mode)
    {
        bool v6 = socket.AddressFamily == AddressFamily.InterNetworkV6;
        var level = v6 ? SocketOptionLevel.IPv6 : SocketOptionLevel.IP;
        if (PacketInfo && !SendOnly)
            socket.SetSocketOption(level, SocketOptionName.PacketInformation, true);
        if (mode == CastMode.Broadcast || this is UdpNode && !v6) socket.EnableBroadcast = true;

        if (MulticastInterface != null)
        {
            var ip = IPAddress.Parse(MulticastInterface);
            if (v6 || ip.AddressFamily != AddressFamily.InterNetwork)
                throw new ArgumentException("Use MulticastInterfaceIndex for IPv6.");
            socket.SetSocketOption(level, SocketOptionName.MulticastInterface, ip.GetAddressBytes());
        }
        if (_interfaceIndex != 0)
        {
            if (!v6) throw new ArgumentException("Use MulticastInterface for IPv4.");
            socket.SetSocketOption(level, SocketOptionName.MulticastInterface, _interfaceIndex);
        }
        socket.SetSocketOption(level, SocketOptionName.MulticastTimeToLive, _ttl);
        socket.MulticastLoopback = _loop;
    }

    internal void JoinDefault(Socket socket, IPAddress group)
    {
        if (!PacketInfo) throw new InvalidOperationException("Enable ReceivePacketInformation to join groups.");
        ChangeGroup(socket, true, group, _interface, _interfaceIndex);
    }

    internal void ClearMemberships()
    {
        lock (_groupGate)
        {
            _memberships.Clear();
            _joined = [];
        }
    }

    private protected void Membership(bool join, string group, string? nic, int index)
    {
        if (SendOnly) throw new InvalidOperationException("SendOnly sockets cannot join or leave groups.");
        var peer = Transport ?? throw new InvalidOperationException("Call Start before changing memberships.");
        if (!PacketInfo) throw new InvalidOperationException("Enable ReceivePacketInformation to join groups.");
        lock (_groupGate)
        {
            if (peer != Transport || !HasStarted) throw new InvalidOperationException("Component stopped.");
            ChangeGroup(peer.Socket, join, IPAddress.Parse(group), nic ?? _interface, index == 0 ? _interfaceIndex : index);
        }
    }

    private void ChangeGroup(Socket socket, bool join, IPAddress group, string? nic, int index)
    {
        if (!IsMulticast(group) || group.AddressFamily != socket.AddressFamily)
            throw new ArgumentException("Expected a multicast group matching the socket family.", nameof(group));
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        bool v6 = group.IsIPv6Multicast;
        if (v6 && nic != null || !v6 && index != 0)
            throw new ArgumentException("Use an IP for IPv4, an interface index for IPv6.");
        var local = nic == null ? null : IPAddress.Parse(nic);
        if (local?.AddressFamily == AddressFamily.InterNetworkV6) throw new ArgumentException("Expected IPv4.", nameof(nic));
        if (IPAddress.Any.Equals(local)) local = null;
        if (v6 && group.ScopeId != 0)
        {
            if (index != 0 && index != group.ScopeId)
                throw new ArgumentException("IPv6 multicast scope and interface index differ.", nameof(index));
            index = checked((int)group.ScopeId);
            // The index is part of the membership key already. A scoped
            // address and the equivalent (group, index) must match on leave.
            group = new IPAddress(group.GetAddressBytes());
        }
        var membership = new MulticastMembership(group, local, index);
        lock (_groupGate)
        {
            if (_memberships.Contains(membership) == join) return;
            var option = join ? SocketOptionName.AddMembership : SocketOptionName.DropMembership;
            try
            {
                if (v6) socket.SetSocketOption(SocketOptionLevel.IPv6, option, new IPv6MulticastOption(group, index));
                else socket.SetSocketOption(SocketOptionLevel.IP, option, new MulticastOption(group, local ?? IPAddress.Any));
            }
            catch (SocketException ex)
            {
                ex.Data["Group"] = group.ToString();
                ex.Data["Interface"] = nic ?? index.ToString();
                ex.Data["Operation"] = option.ToString();
                throw;
            }
            if (join) _memberships.Add(membership);
            else _memberships.Remove(membership);
            _joined = _memberships.Select(m => m.Group).Distinct().ToArray();
        }
    }
}
