namespace SpscSockets;

/// <summary>一个端口同时收发单播、广播和多个多播组。回复自动使用实际来源。</summary>
public sealed class UdpNode : UdpCastComponent
{
    private bool _dual, _packetInfo = true;
    private sealed record Target(string? Host, IPEndPoint Endpoint);
    private volatile Target? _lastTarget;

    public UdpNode() { }
    public UdpNode(int port) => Port = port;
    public UdpNode(string address, int port) : this(port) => Address = address;

    /// <summary>在 IPv6 通配地址上同时接受 IPv4 和 IPv6。需平台支持。</summary>
    public bool DualMode { get => _dual; set => Set(ref _dual, value); }
    /// <summary>纯单播可关闭以复用 SocketAddress。开启时可获取目的地址、网卡及入组。</summary>
    public bool ReceivePacketInformation { get => _packetInfo; set => Set(ref _packetInfo, value); }
    internal override bool PacketInfo => _packetInfo;
    /// <summary>建立监听前通知。在该回调中抛异常将中止本次启动。</summary>
    public event Action<PrepareEvent>? OnPrepareListen;
    private protected override void Prepare(PrepareEvent args) => OnPrepareListen?.Invoke(args);

    /// <summary>启动服务。参数错误或绑定失败时直接抛异常。</summary>
    public void Start() => Open(DualMode);
    /// <summary>启动并指定默认多播或广播目标。省略目标端口时使用实际绑定端口。</summary>
    public void StartWithCast(CastMode mode, string address, int port = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        Open(DualMode, mode, address, port);
    }

    /// <summary>查询当前固定多播或广播目标。</summary>
    public IPEndPoint? GetCastAddress() => Copy(Transport?.Remote);
    /// <summary>加入多播组，IPv4 可指定本地 IP，IPv6 可指定接口号。</summary>
    public void JoinGroup(string group, string? nic = null) => Membership(true, group, nic, 0);
    /// <summary>退出指定组和接口，保留其他组及单播收发。</summary>
    public void LeaveGroup(string group, string? nic = null) => Membership(false, group, nic, 0);
    /// <summary>加入多播组，IPv4 可指定本地 IP，IPv6 可指定接口号。</summary>
    public void JoinGroup(string group, int nic) => Membership(true, group, null, nic);
    /// <summary>退出指定组和接口，保留其他组及单播收发。</summary>
    public void LeaveGroup(string group, int nic) => Membership(false, group, null, nic);

    /// <summary>向目标端点发送。端点可直接使用其他回调取得的 Remote。</summary>
    public bool Send(IPEndPoint target, ReadOnlySpan<byte> data) => SendTo(Snapshot(target), new Payload(data));
    /// <summary>向目标端点发送。端点可直接使用其他回调取得的 Remote。</summary>
    public bool Send(IPEndPoint target, string text, Encoding? encoding = null) =>
        SendTo(Snapshot(target), new Payload(text, encoding));
    /// <summary>向指定 IP 与端口发送字节。发送后可复用源数组。</summary>
    public bool Send(string ip, int port, ReadOnlySpan<byte> data) =>
        SendTo(TargetAddress(ip, port), new Payload(data));
    /// <summary>向目标发送文本，默认 UTF-8。返回 true 表示受理。</summary>
    public bool Send(string ip, int port, string text, Encoding? encoding = null) =>
        SendTo(TargetAddress(ip, port), new Payload(text, encoding));

    /// <summary>向 StartWithCast 设置的默认目标发送。</summary>
    public bool SendCast(ReadOnlySpan<byte> data) => SendDefault(new Payload(data));
    /// <summary>向 StartWithCast 设置的默认目标发送。</summary>
    public bool SendCast(string text, Encoding? encoding = null) => SendDefault(new Payload(text, encoding));
    /// <summary>向 IPv4 广播地址发送。省略地址时使用 255.255.255.255。</summary>
    public bool Broadcast(int port, ReadOnlySpan<byte> data) => Broadcast("255.255.255.255", port, data);
    /// <summary>向 IPv4 广播地址发送。省略地址时使用 255.255.255.255。</summary>
    public bool Broadcast(int port, string text, Encoding? encoding = null) => Broadcast("255.255.255.255", port, text, encoding);
    /// <summary>向 IPv4 广播地址发送。省略地址时使用 255.255.255.255。</summary>
    public bool Broadcast(string address, int port, ReadOnlySpan<byte> data) =>
        SendTo(BroadcastTarget(address, port), new Payload(data));
    /// <summary>向 IPv4 广播地址发送。省略地址时使用 255.255.255.255。</summary>
    public bool Broadcast(string address, int port, string text, Encoding? encoding = null) =>
        SendTo(BroadcastTarget(address, port), new Payload(text, encoding));
    /// <summary>向指定多播组发送，无需先入组。</summary>
    public bool Multicast(string group, int port, ReadOnlySpan<byte> data) =>
        SendTo(GroupTarget(group, port), new Payload(data));
    /// <summary>向指定多播组发送，无需先入组。</summary>
    public bool Multicast(string group, int port, string text, Encoding? encoding = null) =>
        SendTo(GroupTarget(group, port), new Payload(text, encoding));

    // Keep a single immutable snapshot. Sending to arbitrary addresses cannot
    // grow a dictionary, and callers can immediately reuse their IPEndPoint.
    private IPEndPoint Snapshot(IPEndPoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        var last = _lastTarget;
        if (last != null && last.Endpoint.Equals(endpoint)) return last.Endpoint;
        var target = new Target(null, Copy(endpoint));
        _lastTarget = target;
        return target.Endpoint;
    }

    private IPEndPoint TargetAddress(string host, int port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        var last = _lastTarget;
        if (last != null && last.Host == host && last.Endpoint.Port == port) return last.Endpoint;
        var target = new Target(host, new IPEndPoint(IPAddress.Parse(host), port));
        _lastTarget = target;
        return target.Endpoint;
    }

    private bool SendDefault(Payload data)
    {
        var peer = Transport;
        if (peer?.Remote == null) throw new InvalidOperationException("Call StartWithCast to set a default target.");
        return peer.Sender.Submit(data);
    }

    private bool SendTo(IPEndPoint target, Payload data)
    {
        ArgumentNullException.ThrowIfNull(target);
        CheckPort(target.Port);
        if (Transport is not { } peer) return Refuse(0);
        if (target.AddressFamily != peer.Local.AddressFamily && !DualMode)
            throw new ArgumentException("Destination address family differs from the socket.", nameof(target));
        return peer.Sender.Submit(data, target);
    }

    private IPEndPoint BroadcastTarget(string address, int port)
    {
        var target = TargetAddress(address, port);
        if (target.AddressFamily != AddressFamily.InterNetwork ||
            Transport?.Local.AddressFamily == AddressFamily.InterNetworkV6)
            throw new NotSupportedException("Use an IPv4 socket for broadcast.");
        return target;
    }

    private IPEndPoint GroupTarget(string address, int port)
    {
        var target = TargetAddress(address, port);
        if (!IsMulticast(target.Address)) throw new ArgumentException("Not a multicast address.", nameof(address));
        return target;
    }
}
