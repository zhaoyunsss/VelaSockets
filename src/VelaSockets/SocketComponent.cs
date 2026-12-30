namespace VelaSockets;

/// <summary>组件的共同配置、事件和生命周期。停止完成后可以修改配置并重新启动。</summary>
public abstract class SocketComponent : IDisposable, IAsyncDisposable
{
    private readonly object _lifecycle = new();
    private readonly Handlers<ReceiveHandler> _receivers = new();
    private readonly Handlers<Action<SendInfo>> _sent = new();
    [ThreadStatic] private static Stack<SocketComponent>? s_reporting;
    private volatile ComponentRun? _run;
    private volatile ServiceState _state;
    private bool _disposed;
    private long _nextId, _nextRequest;
    private ReuseAddressPolicy _reuseAddress;
    private bool _reusePort;
    private string _address = "";
    private int _port;
    private protected SocketComponent()
    {
        SingleQueue = this is TcpClient or UdpClient or UdpNode or UdpCast;
        Limits = new(this);
        Timeouts = new(this);
        SocketOptions = new(this);
    }

    /// <summary>本轮启动、运行和停止的状态。停止完成后可以再次启动。</summary>
    public ServiceState State => _state;
    /// <summary>仅在组件运行中返回 true。</summary>
    public bool HasStarted => _state == ServiceState.Running;
    /// <summary>本轮所有队列已受理但尚未完成的线上字节数。多线程读取时仅代表当前快照。</summary>
    public long PendingBytes => _run?.PendingBytes ?? 0;
    /// <summary>连接数、积压字节数和积压条数上限。</summary>
    public SocketLimits Limits { get; }
    /// <summary>连接、完整帧、接收空闲、发送及关闭时限。null 表示不设附加期限。</summary>
    public SocketTimeouts Timeouts { get; }
    /// <summary>操作系统缓冲区大小及监听队列长度。</summary>
    public SocketSettings SocketOptions { get; }
    /// <summary>监听地址或固定对端。监听端未指定时默认全部 IPv4 网卡。</summary>
    public string Address { get => _address; set => Set(ref _address, value ?? throw new ArgumentNullException(nameof(value))); }
    /// <summary>监听端口或固定目标端口。监听时用 0 请求系统分配。</summary>
    public int Port { get => _port; set => Set(ref _port, CheckPort(value, true)); }
    /// <summary>启动前显式选择是否允许共享本地地址。默认不主动共享。</summary>
    public ReuseAddressPolicy ReuseAddressPolicy
    {
        get => _reuseAddress;
        set
        {
            if (!Enum.IsDefined(value)) throw new ArgumentOutOfRangeException(nameof(value));
            Set(ref _reuseAddress, value);
        }
    }

    /// <summary>Linux SO_REUSEPORT。只用于分流本地监听端点。其他系统显式请求时抛异常。</summary>
    [SupportedOSPlatform("linux")]
    public bool ReusePort
    {
        get => _reusePort;
        set
        {
            if (value && !OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("SO_REUSEPORT requires Linux.");
            Set(ref _reusePort, value);
        }
    }

    /// <summary>同步接收一条消息或原始片段。回调结束后数据会复用，需要保留时先复制。</summary>
    public event ReceiveHandler OnReceive { add => _receivers.Add(value); remove => _receivers.Remove(value); }
    /// <summary>已受理的消息向本机协议栈提交完成。对端是否处理需要业务回执。</summary>
    public event Action<SendInfo> OnSend { add => _sent.Add(value); remove => _sent.Remove(value); }
    /// <summary>已受理的发送失败或被取消。每个请求最多触发一次。</summary>
    public event Action<SocketFailure>? OnSendFailed;
    /// <summary>接收错误或帧不完整。查看 WillContinue 判断该连接能否继续接收。</summary>
    public event Action<SocketFailure>? OnReceiveFailed;
    /// <summary>运行期故障汇总。配置和启动时已抛出的异常不会重复通知。</summary>
    public event Action<SocketFailure>? OnError;
    /// <summary>一条已建立连接、会话或固定目标通信结束时通知一次。</summary>
    public event Action<CloseInfo>? OnClose;
    /// <summary>本轮所有连接关闭后最后触发一次，启动失败时不触发。</summary>
    public event Action? OnShutdown;

    internal long NextId() => Interlocked.Increment(ref _nextId);
    // All request numbers are issued inside the submitting queue's gate.
    // A client/node has only that gate, even if the application has many writers.
    internal bool SingleQueue { get; }
    internal long NextRequest() => SingleQueue ? ++_nextRequest : Interlocked.Increment(ref _nextRequest);
    internal ComponentRun? Current => _run;
    internal bool PortSharing => _reusePort;
    internal bool HasSendHandlers => _sent.Items.Length != 0;

    internal void Set<T>(ref T field, T value)
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != ServiceState.Stopped)
                throw new InvalidOperationException("Stop the component and await StopAsync() before changing its configuration.");
            field = value;
        }
    }

    internal void SetPositive(ref int field, int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
        Set(ref field, value);
    }

    private protected ComponentRun BeginStart()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != ServiceState.Stopped) throw new InvalidOperationException("Component is already active.");
            _run = new ComponentRun(this);
            _state = ServiceState.Starting;
            return _run;
        }
    }

    private protected void Publish(ComponentRun run)
    {
        lock (_lifecycle)
        {
            if (_run != run || _state != ServiceState.Starting) throw new OperationCanceledException(run.Token);
            run.Started = true;
            _state = ServiceState.Running;
        }
    }

    internal bool TryRetain(ComponentRun run)
    {
        lock (_lifecycle)
        {
            if (_run != run || _state != ServiceState.Running) return false;
            run.Retain();
            return true;
        }
    }

    internal void RequestStop(ComponentRun? run)
    {
        lock (_lifecycle)
        {
            if (run is null || _run != run || _state == ServiceState.Stopping) return;
            _state = ServiceState.Stopping;
        }
        run.Cancel();
    }

    internal void Finished(ComponentRun run)
    {
        if (run.Started && OnShutdown is { } handlers)
            foreach (Action handler in handlers.GetInvocationList())
                try { handler(); }
                catch (Exception ex) { HandlerFailed(ex, nameof(OnShutdown)); }
        lock (_lifecycle)
        {
            _run = null;
            _state = ServiceState.Stopped;
            run.Completion.TrySetResult();
        }
    }

    /// <summary>请求停止。允许在事件回调中调用。</summary>
    public void Stop() => RequestStop(_run);

    /// <summary>在回调外等待全部连接、发送及本轮事件结束。</summary>
    public Task StopAsync()
    {
        var run = _run;
        RequestStop(run);
        return run?.Completion.Task ?? Task.CompletedTask;
    }

    /// <summary>等待当前轮次结束，不会主动停止服务。取消令牌只取消等待。</summary>
    public Task WaitAsync(CancellationToken cancellationToken = default) =>
        (_run?.Completion.Task ?? Task.CompletedTask).WaitAsync(cancellationToken);

    /// <summary>禁止再次启动并请求停止。需要确认资源释放时使用异步释放。</summary>
    public void Dispose()
    {
        lock (_lifecycle) _disposed = true;
        Stop();
        GC.SuppressFinalize(this);
    }

    /// <summary>请求停止并等待所有连接和回调退出。</summary>
    public async ValueTask DisposeAsync()
    {
        Dispose();
        await WaitAsync().ConfigureAwait(false);
    }

    internal void Deliver(Peer peer, ReadOnlySpan<byte> data, IPEndPoint remote,
        IPAddress? destination = null, int index = 0)
    {
        var handlers = _receivers.Items;
        if (handlers.Length == 0) return;
        bool handled = false;
        var message = new ReceivedMessage(peer, data, remote, destination, index, ref handled);
        foreach (var handler in handlers)
        {
            try { handler(message); }
            catch (Exception ex) { HandlerFailed(ex, nameof(OnReceive), peer.Id); }
            if (handled) break;
        }
    }

    internal void Sent(Peer peer, long requestId, int bytes, IPEndPoint? remote)
    {
        var handlers = _sent.Items;
        if (handlers.Length == 0) return;
        var info = new SendInfo(peer.Id, requestId, bytes, remote);
        foreach (var handler in handlers)
            try { handler(info); }
            catch (Exception ex) { HandlerFailed(ex, nameof(OnSend), peer.Id); }
    }

    internal bool Invoke<T>(Action<T>? handlers, T args, string name, long id = 0)
    {
        if (handlers is null) return true;
        bool success = true;
        foreach (Action<T> handler in handlers.GetInvocationList())
        {
            try { handler(args); }
            catch (Exception ex) { success = false; HandlerFailed(ex, name, id); }
        }
        return success;
    }

    internal void Closed(Peer peer, CloseReason reason, Exception? error = null)
    {
        if (OnClose is { } callback)
            Invoke(callback, new CloseInfo(peer.Id, reason, Copy(peer.Remote), peer.Tag, error), nameof(OnClose), peer.Id);
    }

    private void HandlerFailed(Exception ex, string name, long id = 0) =>
        Report(new(Operation.Callback, FailureKind.HandlerError, $"{name}: {ex.Message}", id, Exception: ex, WillContinue: true));

    internal void Report(SocketFailure failure)
    {
        if (OnError is not { } handlers) return;
        // A callback on A can cause a synchronous refusal on B, whose callback
        // in turn sends to A. Track the whole chain, not just its last owner.
        var active = s_reporting ??= new();
        if (active.Contains(this)) return;
        active.Push(this);
        try
        {
            foreach (Action<SocketFailure> handler in handlers.GetInvocationList())
                try { handler(failure); }
                catch (Exception ex) { Trace.TraceError("OnError handler: {0}", ex); }
        }
        finally { active.Pop(); }
    }

    internal void ReceiveFailed(SocketFailure failure)
    {
        Invoke(OnReceiveFailed, failure, nameof(OnReceiveFailed), failure.ConnectionId);
        Report(failure);
    }

    internal void SendFailed(SocketFailure failure)
    {
        Invoke(OnSendFailed, failure, nameof(OnSendFailed), failure.ConnectionId);
        if (failure.Kind != FailureKind.Canceled) Report(failure);
    }

    internal bool Refuse(long id, FailureKind kind = FailureKind.NotConnected, IPEndPoint? remote = null,
        ComponentRun? source = null)
    {
        ObjectDisposedException.ThrowIf(_disposed && _state == ServiceState.Stopped, this);
        // A refusal happens on the caller's thread, outside the I/O loops.
        // Retain this run so that Shutdown cannot pass a still-running handler.
        if (OnError is not null && (source ?? _run) is { } run && TryRetain(run))
        {
            try { Report(new(Operation.Send, kind, $"Send rejected: {kind}", id, Copy(remote), WillContinue: true)); }
            finally { run.Release(); }
        }
        return false;
    }

    internal static FailureKind Classify(Exception ex) => ex switch
    {
        SocketException => FailureKind.SocketError,
        OperationCanceledException => FailureKind.Canceled,
        PlatformNotSupportedException => FailureKind.Configuration,
        _ => FailureKind.Unexpected
    };
}
