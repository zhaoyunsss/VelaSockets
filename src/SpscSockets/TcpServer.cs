namespace SpscSockets;

/// <summary>多连接 TCP 监听器。端口为 0 时可用 GetLocalAddress 查询实际端口。</summary>
public sealed class TcpServer : TcpMultiComponent
{
    private bool _dual;
    private volatile Socket? _listener;
    private volatile IPEndPoint? _local;
    public TcpServer() { }
    public TcpServer(int port) => Port = port;
    public TcpServer(string address, int port) : this(port) => Address = address;

    /// <summary>在 IPv6 通配地址上同时接受 IPv4 和 IPv6。需平台支持。</summary>
    public bool DualMode { get => _dual; set => Set(ref _dual, value); }
    /// <summary>建立监听前通知。在该回调中抛异常将中止本次启动。</summary>
    public event Action<PrepareEvent>? OnPrepareListen;
    /// <summary>接入审核，可在回调内调用 Reject。主动发送请等到 OnConnect。</summary>
    public event Action<AcceptEvent>? OnAccept;
    /// <summary>接入审核通过后触发，此时可按 ConnectionId 主动发送欢迎消息。</summary>
    public event Action<ConnectionEvent>? OnConnect;
    /// <summary>查询实际本地端点，监听端口为 0 时可用来获得系统分配的端口。</summary>
    public IPEndPoint? GetLocalAddress() => Copy(_local);
    /// <summary>读取实际套接字配置，连接不存在时返回 null。</summary>
    public SocketOptionsInfo? GetSocketOptions() => _listener is { } socket ? SocketFactory.Inspect(socket) : null;

    /// <summary>启动服务。参数错误或绑定失败时直接抛异常。</summary>
    public void Start()
    {
        var run = BeginStart();
        Socket? socket = null;
        try
        {
            ValidateTcp();
            var ip = BindIp(Address, DualMode ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork);
            if (DualMode && !ip.Equals(IPAddress.IPv6Any)) throw new ArgumentException("DualMode requires ::.");
            OnPrepareListen?.Invoke(new(0, ip.ToString(), Port, null));
            socket = SocketFactory.Create(this, ip.AddressFamily, true, DualMode);
            SocketFactory.ApplyTcp(this, socket);
            socket.Bind(new IPEndPoint(ip, Port));
            if (SocketOptions.Backlog is int backlog) socket.Listen(backlog);
            else socket.Listen();
            _local = (IPEndPoint)socket.LocalEndPoint!;
            _listener = socket;
            Publish(run);
        }
        catch
        {
            _listener = null;
            _local = null;
            socket?.Dispose();
            run.FailStart();
            throw;
        }
        _ = AcceptLoopAsync(run, socket);
    }

    private async Task AcceptLoopAsync(ComponentRun run, Socket listener)
    {
        try
        {
            int count = SocketOptions.AcceptConcurrency;
            if (count == 1) await AcceptWorkerAsync(run, listener).ConfigureAwait(false);
            else
            {
                var workers = new Task[count];
                for (int i = 0; i < workers.Length; i++)
                    workers[i] = AcceptWorkerAsync(run, listener);
                await Task.WhenAll(workers).ConfigureAwait(false);
            }
        }
        finally
        {
            _listener = null;
            _local = null;
            listener.Dispose();
            RequestStop(run);
            run.Release();
        }
    }

    private async Task AcceptWorkerAsync(ComponentRun run, Socket listener)
    {
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            while (!run.Stopping)
            {
                Socket socket;
                try { socket = await listener.AcceptAsync(run.Token).ConfigureAwait(false); }
                catch (SocketException ex) when (!run.Stopping && ex.SocketErrorCode is
                    SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Interrupted)
                {
                    Report(new(Operation.Accept, FailureKind.SocketError, ex.Message, Exception: ex, WillContinue: true));
                    continue;
                }
                if (!TryRetain(run)) { socket.Dispose(); break; }
                if (!Reserve())
                {
                    var remote = socket.RemoteEndPoint as IPEndPoint;
                    socket.Dispose();
                    run.Release();
                    Report(new(Operation.Accept, FailureKind.ConnectionLimit, "Connection limit reached.", Remote: remote, WillContinue: true));
                    continue;
                }

                var id = NextId();
                bool registered = false;
                try
                {
                    SocketFactory.ApplyBuffers(this, socket);
                    SocketFactory.ApplyTcp(this, socket);
                    var peer = new TcpPeer(run, socket, id);
                    if (OnAccept is { } handlers)
                    {
                        var args = new AcceptEvent(peer);
                        if (!Invoke(handlers, args, nameof(OnAccept), id) || args.Rejected) continue;
                    }
                    if (run.Stopping) continue;
                    Register(peer);
                    registered = true;
                    if (OnConnect is { } connected)
                        Invoke(connected, new ConnectionEvent(peer), nameof(OnConnect), id);
                    _ = ServeAsync(peer);
                }
                catch (Exception ex)
                {
                    Report(new(Operation.Configure, Classify(ex), ex.Message, id,
                        Exception: ex, WillContinue: true));
                }
                finally
                {
                    if (!registered)
                    {
                        socket.Dispose();
                        ReleaseSlot();
                        run.Release();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            if (!run.Stopping) Report(new(Operation.Listen, Classify(ex), ex.Message, Exception: ex));
        }
        finally
        {
            // A terminal listener failure must also cancel every sibling accept.
            RequestStop(run);
        }
    }
}
