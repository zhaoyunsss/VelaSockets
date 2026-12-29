namespace SpscSockets;

/// <summary>固定单播目标。Connect 完成只表示本地已就绪。</summary>
public sealed class UdpClient : UdpComponent
{
    private int _bindPort;
    private bool _sendOnly;
    private string? _bindAddress;
    public UdpClient() { }
    public UdpClient(string address, int port) => (Address, Port) = (address, port);
    /// <summary>可选本地源 IP。未指定时由系统选择。</summary>
    public string? BindAddress { get => _bindAddress; set => Set(ref _bindAddress, value); }
    /// <summary>本地源端口。默认 0，由系统分配。</summary>
    public int BindPort { get => _bindPort; set => Set(ref _bindPort, CheckPort(value, true)); }
    /// <summary>只发送数据，不启动接收循环。</summary>
    public bool SendOnly { get => _sendOnly; set => Set(ref _sendOnly, value); }
    private protected override bool IsSendOnly => _sendOnly;

    /// <summary>连接前通知。参数或本地绑定失败由发起调用直接抛出。</summary>
    public event Action<PrepareEvent>? OnPrepareConnect;
    /// <summary>通信已就绪。多连接组件可在此回调中按 ID 发送。</summary>
    public event Action<ConnectionEvent>? OnConnect;
    private protected override void Prepare(PrepareEvent args) => OnPrepareConnect?.Invoke(args);
    private protected override void Connected(Peer peer) => Invoke(OnConnect, new ConnectionEvent(peer), nameof(OnConnect), peer.Id);

    /// <summary>连接固定目标。失败时直接抛出异常。</summary>
    public void Connect() => Open();
    /// <summary>查询目标端点，尚未连接或 ID 已失效时返回 null。</summary>
    public IPEndPoint? GetRemoteAddress() => Copy(Transport?.Remote);
    /// <summary>向固定目标发送字节正文。返回 true 表示已受理，调用返回后可复用源数组。</summary>
    public bool Send(ReadOnlySpan<byte> data) => Transport?.Sender.Submit(new Payload(data)) ?? Refuse(0);
    /// <summary>向目标发送文本，默认 UTF-8。返回 true 表示受理。</summary>
    public bool Send(string text, Encoding? encoding = null) => Transport?.Sender.Submit(new Payload(text, encoding)) ?? Refuse(0);
}
