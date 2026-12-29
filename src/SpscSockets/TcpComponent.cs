namespace SpscSockets;

/// <summary>TCP 客户端、服务端和多目标代理共享的配置。</summary>
public abstract class TcpComponent : SocketComponent
{
    private bool _keepAlive, _noDelay;
    private TimeSpan? _time, _interval;
    private int? _retryCount;
    private int _maxFrame = 1 << 20, _readSize = 16 << 10;
    private TcpFraming _framing;
    private protected TcpComponent() { }

    /// <summary>Raw、LengthPrefix、Lines 或 FixedSize(n)。请在两端使用相同的消息边界。</summary>
    public TcpFraming Framing { get => _framing; set => Set(ref _framing, value); }
    /// <summary>正文长度上限，不含帧头或换行。Raw 不受此限制。</summary>
    public int MaxFrameBytes
    {
        get => _maxFrame;
        set
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, Array.MaxLength - 4);
            SetPositive(ref _maxFrame, value);
        }
    }

    /// <summary>每条连接初始借用的接收缓冲区大小。操作系统缓冲区由 SocketOptions 配置。</summary>
    public int ReadBufferSize
    {
        get => _readSize;
        set
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, Array.MaxLength);
            SetPositive(ref _readSize, value);
        }
    }

    /// <summary>禁用 Nagle 算法。适合追求小消息响应速度的协议。</summary>
    public bool NoDelay { get => _noDelay; set => Set(ref _noDelay, value); }
    /// <summary>开启系统 TCP 保活，未设置的细项沿用系统值。</summary>
    public bool KeepAlive { get => _keepAlive; set => Set(ref _keepAlive, value); }
    /// <summary>空闲多久开始探测，单位为正整数秒。需先开启 KeepAlive。</summary>
    public TimeSpan? KeepAliveTime { get => _time; set => Set(ref _time, WholeSeconds(value)); }
    /// <summary>探测无应答时再次探测的间隔，需正整数秒。</summary>
    public TimeSpan? KeepAliveInterval { get => _interval; set => Set(ref _interval, WholeSeconds(value)); }
    /// <summary>连续未收到应答时的探测次数上限，需平台支持。</summary>
    public int? KeepAliveRetryCount
    {
        get => _retryCount;
        set
        {
            if (value is <= 0) throw new ArgumentOutOfRangeException(nameof(value));
            Set(ref _retryCount, value);
        }
    }

    private static TimeSpan? WholeSeconds(TimeSpan? value)
    {
        if (value is { } t && (t <= TimeSpan.Zero || t.Ticks % TimeSpan.TicksPerSecond != 0
            || t.TotalSeconds > int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(value), "Expected positive whole seconds.");
        return value;
    }

    private protected void ValidateTcp()
    {
        if (!KeepAlive && (KeepAliveTime != null || KeepAliveInterval != null || KeepAliveRetryCount != null))
            throw new InvalidOperationException("Set KeepAlive = true before specifying probe settings.");
        if (Framing.Mode == FrameMode.Raw && Timeouts.Frame != null)
            throw new InvalidOperationException("Frame timeout requires framing.");
        if (Framing.Mode == FrameMode.FixedSize && Framing.Size > MaxFrameBytes)
            throw new ArgumentException("FixedSize exceeds MaxFrameBytes.");
    }
}

/// <summary>根据 ConnectionId 管理多条独立的 TCP 连接。</summary>
public abstract class TcpMultiComponent : TcpComponent
{
    private readonly ConcurrentDictionary<long, TcpPeer> _peers = new();
    private readonly object _membership = new();
    private volatile TcpPeer[]? _targets;
    private int _slots;
    private protected TcpMultiComponent() { }

    /// <summary>当前已登记的连接或会话数。</summary>
    public int ConnectionCount => _peers.Count;
    /// <summary>复制当前所有活动 ID。关闭后的 ID 不会指向下一条连接。</summary>
    public long[] GetAllConnectionIds() => _peers.Keys.ToArray();
    /// <summary>取得当前连接状态快照，不存在时返回 null。</summary>
    public ConnectionInfo? GetConnection(long id) => Find(id)?.Info();
    /// <summary>查询实际本地端点，监听端口为 0 时可用来获得系统分配的端口。</summary>
    public IPEndPoint? GetLocalAddress(long id) => Copy(Find(id)?.Local);
    /// <summary>查询目标端点，尚未连接或 ID 已失效时返回 null。</summary>
    public IPEndPoint? GetRemoteAddress(long id) => Copy(Find(id)?.Remote);
    /// <summary>按 ID 查询业务对象，数据包回调中也可直接读取 Tag。</summary>
    public object? GetExtra(long id) => Find(id)?.Tag;
    /// <summary>给连接或会话关联一个业务对象。无效 ID 返回 false。</summary>
    public bool SetExtra(long id, object? tag)
    {
        if (Find(id) is not { } peer) return false;
        peer.Tag = tag;
        return true;
    }

    /// <summary>读取实际套接字配置，连接不存在时返回 null。</summary>
    public SocketOptionsInfo? GetSocketOptions(long id) =>
        Find(id) is { } peer ? SocketFactory.Inspect(peer.Socket) : null;
    /// <summary>暂停交付本连接的后续消息。恢复时继续处理已有的消息片段。</summary>
    public bool PauseReceive(long id) => Find(id)?.Pause() ?? false;
    /// <summary>恢复暂停的接收和相关业务计时。</summary>
    public bool ResumeReceive(long id) => Find(id)?.Resume() ?? false;
    /// <summary>请求结束指定连接或会话，其他连接继续工作。</summary>
    public bool Disconnect(long id) => Find(id)?.Close(CloseReason.Disconnected) ?? false;
    /// <summary>等待本地发送队列清空，取消等待不会取消已受理的发送。</summary>
    public Task WaitForSendIdleAsync(long id, CancellationToken cancellationToken = default) =>
        Find(id)?.Sender.WaitForIdleAsync(cancellationToken) ?? Task.CompletedTask;

    /// <summary>向指定连接发送一份字节正文。返回后可立即复用源数组。</summary>
    public bool Send(long id, ReadOnlySpan<byte> data) => SendTo(id, new Payload(data));
    /// <summary>向指定连接发送文本。省略编码时使用 UTF-8。</summary>
    public bool Send(long id, string text, Encoding? encoding = null) => SendTo(id, new Payload(text, encoding));
    /// <summary>向所有当前连接或会话发送字节，返回受理和拒绝数量。</summary>
    public SendAllResult SendAll(ReadOnlySpan<byte> data) => FanOut.Send(Targets(), new Payload(data));
    /// <summary>向所有当前连接或会话发送文本，默认 UTF-8。</summary>
    public SendAllResult SendAll(string text, Encoding? encoding = null) => FanOut.Send(Targets(), new Payload(text, encoding));

    private bool SendTo(long id, Payload payload) => Find(id)?.Sender.Submit(payload) ?? Refuse(id);

    private TcpPeer[] Targets()
    {
        if (_targets is { } current) return current;
        lock (_membership) return _targets ??= _peers.Values.ToArray();
    }

    private TcpPeer? Find(long id) => _peers.TryGetValue(id, out var peer) ? peer : null;

    private protected bool Reserve()
    {
        if (Interlocked.Increment(ref _slots) <= Limits.MaxConnections) return true;
        ReleaseSlot();
        return false;
    }

    private protected void ReleaseSlot() => Interlocked.Decrement(ref _slots);
    private protected void Register(TcpPeer peer)
    {
        lock (_membership)
        {
            _peers[peer.Id] = peer;
            _targets = null;
        }
    }

    private protected async Task ServeAsync(TcpPeer peer)
    {
        try
        {
            await peer.ReceiveAsync().ConfigureAwait(false);
            lock (_membership)
            {
                _peers.TryRemove(peer.Id, out _);
                _targets = null;
            }
            ReleaseSlot();
            Closed(peer, peer.Reason, peer.Error);
        }
        finally { peer.Run.Release(); }
    }
}
