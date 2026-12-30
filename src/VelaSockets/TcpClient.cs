namespace VelaSockets;

/// <summary>一个主动连接。Connect 等待建连，UI 程序可使用 ConnectAsync。</summary>
public sealed class TcpClient : TcpComponent
{
    private volatile TcpPeer? _peer;
    private string? _bindAddress;
    private int _bindPort;

    public TcpClient() { }
    public TcpClient(string address, int port) => (Address, Port) = (address, port);
    /// <summary>可选本地源 IP。未指定时由系统选择。</summary>
    public string? BindAddress { get => _bindAddress; set => Set(ref _bindAddress, value); }
    /// <summary>本地源端口。默认 0，由系统分配。</summary>
    public int BindPort { get => _bindPort; set => Set(ref _bindPort, CheckPort(value, true)); }
    /// <summary>连接前通知。参数或本地绑定失败由发起调用直接抛出。</summary>
    public event Action<PrepareEvent>? OnPrepareConnect;
    /// <summary>通信已就绪。多连接组件可在此回调中按 ID 发送。</summary>
    public event Action<ConnectionEvent>? OnConnect;

    /// <summary>连接固定目标。失败时直接抛出异常。</summary>
    public void Connect() => ConnectAsync().GetAwaiter().GetResult();

    /// <summary>异步连接。超时包含域名解析和全部候选地址。取消令牌只作用于建连。</summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        var run = BeginStart();
        Socket? socket = null;
        TcpPeer peer;
        try
        {
            ValidateTcp();
            cancellationToken.ThrowIfCancellationRequested();
            var id = NextId();
            OnPrepareConnect?.Invoke(new(id, Address, Port, null));
            var dial = new Dial(run, Address, Port, BindAddress, BindPort);
            socket = await dial.ConnectAsync(cancellationToken).ConfigureAwait(false);
            peer = new TcpPeer(run, socket, id, Address);
            _peer = peer;
            Publish(run);
        }
        catch
        {
            _peer = null;
            socket?.Dispose();
            run.FailStart();
            throw;
        }

        Invoke(OnConnect, new ConnectionEvent(peer), nameof(OnConnect), peer.Id);
        _ = ServeAsync(peer);
    }

    private async Task ServeAsync(TcpPeer peer)
    {
        try
        {
            await peer.ReceiveAsync().ConfigureAwait(false);
            RequestStop(peer.Run);
            _peer = null;
            Closed(peer, peer.Reason, peer.Error);
        }
        finally { peer.Run.Release(); }
    }

    /// <summary>向固定目标发送字节正文。返回 true 表示已受理，调用返回后可复用源数组。</summary>
    public bool Send(ReadOnlySpan<byte> data) => _peer?.Sender.Submit(new Payload(data)) ?? Refuse(0);
    /// <summary>向目标发送文本，默认 UTF-8。返回 true 表示受理。</summary>
    public bool Send(string text, Encoding? encoding = null) => _peer?.Sender.Submit(new Payload(text, encoding)) ?? Refuse(0);
    /// <summary>等待发送队列清空，避免生产者反复轮询。只表示本地处理结束，失败仍由 OnSendFailed 通知。</summary>
    public Task WaitForSendIdleAsync(CancellationToken cancellationToken = default) =>
        _peer?.Sender.WaitForIdleAsync(cancellationToken) ?? Task.CompletedTask;
    /// <summary>暂停交付本连接的后续消息。恢复时继续处理已有的消息片段。</summary>
    public bool PauseReceive() => _peer?.Pause() ?? false;
    /// <summary>恢复暂停的接收和相关业务计时。</summary>
    public bool ResumeReceive() => _peer?.Resume() ?? false;
    /// <summary>请求结束当前连接，重连前应等待 StopAsync 完成。</summary>
    public void Disconnect() => Stop();
    /// <summary>查询实际本地端点，监听端口为 0 时可用来获得系统分配的端口。</summary>
    public IPEndPoint? GetLocalAddress() => Copy(_peer?.Local);
    /// <summary>查询目标端点，尚未连接或 ID 已失效时返回 null。</summary>
    public IPEndPoint? GetRemoteAddress() => Copy(_peer?.Remote);
    /// <summary>取得当前连接状态快照，不存在时返回 null。</summary>
    public ConnectionInfo? GetConnection() => _peer?.Info();
    /// <summary>读取实际套接字配置，连接不存在时返回 null。</summary>
    public SocketOptionsInfo? GetSocketOptions() => _peer is { } peer ? SocketFactory.Inspect(peer.Socket) : null;
}
