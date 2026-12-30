namespace VelaSockets;

/// <summary>按来源 IP 和端口建立 UDP 会话。支持回复、群发、断开及业务空闲回收。</summary>
public sealed class UdpServer : UdpComponent
{
    private sealed class Session(ComponentRun run, Socket socket, long id, IPEndPoint remote, IPEndPoint local)
        : Peer(run, socket, id, remote, local: local)
    {
        internal bool Delivering;
        internal TaskCompletionSource? Returned;
        internal Task Closed = Task.CompletedTask;
    }

    private readonly object _gate = new();
    private readonly Dictionary<IPEndPoint, Session> _byEndpoint = [];
    private readonly Dictionary<long, Session> _byId = [];
    private readonly HashSet<Session> _retiring = [];
    private volatile Session[]? _targets;
    private Task _expiry = Task.CompletedTask;
    private bool _dual;

    public UdpServer() { }
    public UdpServer(int port) => Port = port;
    public UdpServer(string address, int port) : this(port) => Address = address;

    /// <summary>在 IPv6 通配地址上同时接受 IPv4 和 IPv6。需平台支持。</summary>
    public bool DualMode { get => _dual; set => Set(ref _dual, value); }
    /// <summary>建立监听前通知。在该回调中抛异常将中止本次启动。</summary>
    public event Action<PrepareEvent>? OnPrepareListen;
    /// <summary>接入审核，可在回调内调用 Reject。主动发送请等到 OnConnect。</summary>
    public event Action<AcceptEvent>? OnAccept;
    /// <summary>创建会话后、交付首包前触发。连接 ID 已可用于单播。</summary>
    public event Action<ConnectionEvent>? OnConnect;
    private protected override void Prepare(PrepareEvent args) => OnPrepareListen?.Invoke(args);
    /// <summary>启动服务。参数错误或绑定失败时直接抛异常。</summary>
    public void Start() => Open(DualMode);

    /// <summary>当前已登记的连接或会话数。</summary>
    public int ConnectionCount { get { lock (_gate) return _byId.Count; } }
    /// <summary>复制当前所有活动 ID。关闭后的 ID 不会指向下一条连接。</summary>
    public long[] GetAllConnectionIds() { lock (_gate) return _byId.Keys.ToArray(); }
    /// <summary>取得当前连接状态快照，不存在时返回 null。</summary>
    public ConnectionInfo? GetConnection(long id) => Find(id)?.Info();
    /// <summary>查询目标端点，尚未连接或 ID 已失效时返回 null。</summary>
    public IPEndPoint? GetRemoteAddress(long id) => Copy(Find(id)?.Remote);
    /// <summary>查询实际本地端点，监听端口为 0 时可用来获得系统分配的端口。</summary>
    public IPEndPoint? GetLocalAddress(long id) => Copy(Find(id)?.Local);
    /// <summary>按 ID 查询业务对象，数据包回调中也可直接读取 Tag。</summary>
    public object? GetExtra(long id) => Find(id)?.Tag;
    /// <summary>给连接或会话关联一个业务对象。无效 ID 返回 false。</summary>
    public bool SetExtra(long id, object? tag)
    {
        if (Find(id) is not { } session) return false;
        session.Tag = tag;
        return true;
    }

    /// <summary>请求结束指定连接或会话，其他连接继续工作。</summary>
    public bool Disconnect(long id)
    {
        lock (_gate)
        {
            if (!_byId.TryGetValue(id, out var session)) return false;
            Retire(session, CloseReason.Disconnected);
            return true;
        }
    }

    /// <summary>向指定连接发送一份字节正文。返回后可立即复用源数组。</summary>
    public bool Send(long id, ReadOnlySpan<byte> data) => Find(id)?.Sender.Submit(new Payload(data)) ?? Refuse(id);
    /// <summary>等待本地发送队列清空，取消等待不会取消已受理的发送。</summary>
    public Task WaitForSendIdleAsync(long id, CancellationToken cancellationToken = default) =>
        Find(id)?.Sender.WaitForIdleAsync(cancellationToken) ?? Task.CompletedTask;
    internal Task WaitForSessionsAsync(CancellationToken token)
    {
        lock (_gate)
            return Task.WhenAll(_byId.Values.Concat(_retiring).Select(s => s.Sender.WaitForIdleAsync(token)));
    }
    /// <summary>向指定连接发送文本。省略编码时使用 UTF-8。</summary>
    public bool Send(long id, string text, Encoding? encoding = null) =>
        Find(id)?.Sender.Submit(new Payload(text, encoding)) ?? Refuse(id);
    /// <summary>向所有当前连接或会话发送字节，返回受理和拒绝数量。</summary>
    public SendAllResult SendAll(ReadOnlySpan<byte> data) => FanOut.Send(Targets(), new Payload(data));
    /// <summary>向所有当前连接或会话发送文本，默认 UTF-8。</summary>
    public SendAllResult SendAll(string text, Encoding? encoding = null) => FanOut.Send(Targets(), new Payload(text, encoding));

    private Session[] Targets()
    {
        if (_targets is { } current) return current;
        lock (_gate) return _targets ??= _byId.Values.ToArray();
    }

    private Session? Find(long id)
    {
        lock (_gate) return _byId.GetValueOrDefault(id);
    }

    internal void Dispatch(Peer transport, IPEndPoint remote, ReadOnlySpan<byte> data)
    {
        Session? session;
        bool full;
        lock (_gate)
        {
            session = _byEndpoint.GetValueOrDefault(remote);
            if (session != null) session.Delivering = true;
            full = _byId.Count >= Limits.MaxConnections;
        }
        if (session == null)
        {
            if (full)
            {
                Report(new(Operation.Accept, FailureKind.ConnectionLimit, "Session limit reached.",
                    Remote: Copy(remote), WillContinue: true));
                return;
            }
            session = new(transport.Run, transport.Socket, NextId(), remote, transport.Local);
            if (OnAccept is { } handlers)
            {
                var args = new AcceptEvent(session);
                if (!Invoke(handlers, args, nameof(OnAccept), session.Id) || args.Rejected) return;
            }
            if (transport.Run.Stopping) return;
            lock (_gate)
            {
                _byEndpoint.Add(remote, session);
                _byId.Add(session.Id, session);
                _targets = null;
                session.Delivering = true;
            }
            if (OnConnect is { } connected)
                Invoke(connected, new ConnectionEvent(session), nameof(OnConnect), session.Id);
        }
        try
        {
            if (session.Returned != null || transport.Run.Stopping) return;
            session.Touch();
            Deliver(session, data, remote);
        }
        finally
        {
            lock (_gate)
            {
                session.Delivering = false;
                session.Returned?.TrySetResult();
            }
        }
    }

    private void Retire(Session session, CloseReason reason)
    {
        _byId.Remove(session.Id);
        _targets = null;
        _byEndpoint.Remove(session.Remote!);
        session.Sender.Seal();
        if (session.Delivering) session.Returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _retiring.Add(session);
        session.Closed = FinishAsync(session, reason);
    }

    private async Task FinishAsync(Session session, CloseReason reason)
    {
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        if (session.Returned is { } pending) await pending.Task.ConfigureAwait(false);
        if (!await session.Sender.DrainAsync().ConfigureAwait(false)) reason = CloseReason.CloseTimeout;
        Closed(session, reason);
        lock (_gate) _retiring.Remove(session);
    }

    internal void StartExpiry(ComponentRun run)
    {
        if (Timeouts.ReceiveIdle is { } timeout) _expiry = ExpireAsync(run.Token, timeout);
    }

    private async Task ExpireAsync(CancellationToken token, TimeSpan timeout)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(Math.Clamp(timeout.TotalMilliseconds / 4, 1, 500)));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                lock (_gate)
                {
                    foreach (var session in _byId.Values)
                        if (!session.Delivering && session.IdleFor >= timeout)
                            Retire(session, CloseReason.IdleTimeout);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    internal async Task CloseSessionsAsync()
    {
        await _expiry.ConfigureAwait(false);
        Task[] pending;
        lock (_gate)
        {
            foreach (var session in _byId.Values) Retire(session, CloseReason.Stopped);
            pending = _retiring.Select(s => s.Closed).ToArray();
        }
        await Task.WhenAll(pending).ConfigureAwait(false);
    }
}
