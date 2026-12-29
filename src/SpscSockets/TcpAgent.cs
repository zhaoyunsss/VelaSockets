namespace SpscSockets;

/// <summary>一个 Agent 并发管理多个主动连接。连接结果通过 OnConnect 或 OnError 通知。</summary>
public sealed class TcpAgent : TcpMultiComponent
{
    /// <summary>连接前通知。参数或本地绑定失败由发起调用直接抛出。</summary>
    public event Action<PrepareEvent>? OnPrepareConnect;
    /// <summary>通信已就绪。多连接组件可在此回调中按 ID 发送。</summary>
    public event Action<ConnectionEvent>? OnConnect;

    /// <summary>启动服务。参数错误或绑定失败时直接抛异常。</summary>
    public void Start()
    {
        var run = BeginStart();
        try { ValidateTcp(); Publish(run); }
        catch { run.FailStart(); throw; }
        run.Release();
    }

    /// <summary>提交连接请求并返回 ID。可选业务对象、本地源 IP 和源端口。</summary>
    public long Connect(string host, int port, object? tag = null, string? bindAddress = null, int bindPort = 0,
        CancellationToken cancellationToken = default)
    {
        Connect(host, port, out var id, tag, bindAddress, bindPort, cancellationToken);
        return id;
    }

    /// <summary>提交连接请求并写出 ID。受理后的连接结果由 OnConnect 或 OnError 通知。</summary>
    public void Connect(string host, int port, out long connectionId, object? tag = null,
        string? bindAddress = null, int bindPort = 0, CancellationToken cancellationToken = default)
    {
        connectionId = 0;
        var run = Current;
        if (run == null || !TryRetain(run)) throw new InvalidOperationException("Call Start() before Connect().");
        bool reserved = Reserve();
        try
        {
            if (!reserved) throw new InvalidOperationException("Connection limit reached.");
            cancellationToken.ThrowIfCancellationRequested();
            var id = NextId();
            OnPrepareConnect?.Invoke(new(id, host, port, tag));
            var dial = new Dial(run, host, port, bindAddress, bindPort);
            connectionId = id;
            _ = ConnectCoreAsync(run, dial, id, host, port, tag, cancellationToken);
        }
        catch
        {
            if (reserved) ReleaseSlot();
            run.Release();
            throw;
        }
    }

    private async Task ConnectCoreAsync(ComponentRun run, Dial dial, long id, string host, int port,
        object? tag, CancellationToken token)
    {
        Socket? socket = null;
        TcpPeer peer;
        try
        {
            socket = await dial.ConnectAsync(token).ConfigureAwait(false);
            run.Token.ThrowIfCancellationRequested();
            peer = new TcpPeer(run, socket, id, host, tag);
            Register(peer);
        }
        catch (Exception ex)
        {
            socket?.Dispose();
            ReleaseSlot();
            var kind = ex is TimeoutException ? FailureKind.ConnectTimeout : Classify(ex);
            if (!run.Stopping)
                Report(new(Operation.Connect, kind, ex.Message, id,
                    IPAddress.TryParse(host, out var ip) ? new IPEndPoint(ip, port) : null, ex, true,
                    Host: host, TargetPort: port, Tag: tag));
            run.Release();
            return;
        }
        Invoke(OnConnect, new ConnectionEvent(peer), nameof(OnConnect), id);
        await ServeAsync(peer).ConfigureAwait(false);
    }
}
