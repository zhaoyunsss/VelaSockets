namespace VelaSockets;

/// <summary>固定多播组或 IPv4 广播地址。Send 发给组，收到消息时 Reply 回复实际来源。</summary>
public sealed class UdpCast : UdpCastComponent
{
    private string? _bindAddress;
    private int? _bindPort;
    private CastMode _mode;

    public UdpCast() { }
    public UdpCast(CastMode mode, string address, int port) => (Mode, Address, Port) = (mode, address, port);
    /// <summary>固定一个多播组，连接时自动入组。只发送时可设 SendOnly。</summary>
    public static UdpCast Multicast(string group, int port) => new(CastMode.Multicast, group, port);
    /// <summary>固定一个 IPv4 广播目标。</summary>
    public static UdpCast Broadcast(int port, string address = "255.255.255.255") => new(CastMode.Broadcast, address, port);

    /// <summary>可选本地源 IP。未指定时由系统选择。</summary>
    public string? BindAddress { get => _bindAddress; set => Set(ref _bindAddress, value); }
    /// <summary>本地端口。默认收发时取目标端口，只发时由系统分配。</summary>
    public int? BindPort { get => _bindPort; set => Set(ref _bindPort, value is int port ? CheckPort(port, true) : null); }
    public CastMode Mode
    {
        get => _mode;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            Set(ref _mode, value);
        }
    }

    /// <summary>连接前通知。参数或本地绑定失败由发起调用直接抛出。</summary>
    public event Action<PrepareEvent>? OnPrepareConnect;
    /// <summary>通信已就绪。多连接组件可在此回调中按 ID 发送。</summary>
    public event Action<ConnectionEvent>? OnConnect;
    private protected override void Prepare(PrepareEvent args) => OnPrepareConnect?.Invoke(args);
    private protected override void Connected(Peer peer) => Invoke(OnConnect, new ConnectionEvent(peer), nameof(OnConnect), peer.Id);
    /// <summary>连接固定目标。失败时直接抛出异常。</summary>
    public void Connect() => Open(mode: Mode);
    /// <summary>查询当前固定多播或广播目标。</summary>
    public IPEndPoint? GetCastAddress() => Copy(Transport?.Remote);
    /// <summary>向固定目标发送字节正文。返回 true 表示已受理，调用返回后可复用源数组。</summary>
    public bool Send(ReadOnlySpan<byte> data) => Transport?.Sender.Submit(new Payload(data)) ?? Refuse(0);
    /// <summary>向目标发送文本，默认 UTF-8。返回 true 表示受理。</summary>
    public bool Send(string text, Encoding? encoding = null) => Transport?.Sender.Submit(new Payload(text, encoding)) ?? Refuse(0);
}
