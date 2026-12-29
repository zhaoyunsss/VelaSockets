namespace SpscSockets;

/// <summary>所有以字节计的限额都独立于内核 Socket 收发缓冲区。</summary>
public sealed class SocketLimits
{
    private readonly SocketComponent _owner;
    internal SocketLimits(SocketComponent owner) => _owner = owner;
    private int _connections = 10_000, _pending = 4 << 20, _total = 64 << 20, _sends = 1024;

    /// <summary>每个组件的并发连接或会话上限。Agent 的在途连接也计入，默认 10,000。</summary>
    public int MaxConnections
    {
        get => _connections;
        set
        {
            if (_owner is not (TcpMultiComponent or UdpServer))
                throw new InvalidOperationException("MaxConnections requires a server or TcpAgent.");
            _owner.SetPositive(ref _connections, value);
        }
    }
    /// <summary>每个发送队列的字节上限，含帧头和行尾。默认 4 MiB。</summary>
    public int MaxPendingBytes { get => _pending; set => _owner.SetPositive(ref _pending, value); }
    /// <summary>所有发送队列合计上限。默认 64 MiB。</summary>
    public int MaxTotalPendingBytes { get => _total; set => _owner.SetPositive(ref _total, value); }
    /// <summary>每个发送队列的请求数上限，包含正在发送的请求，也限制零字节 UDP 包。</summary>
    public int MaxPendingSends
    {
        get => _sends;
        set
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 1 << 20);
            _owner.SetPositive(ref _sends, value);
        }
    }
}

/// <summary>以 TimeSpan 设置通信超时。可选项设为 null 表示不加额外期限。</summary>
public sealed class SocketTimeouts
{
    private readonly SocketComponent _owner;
    internal SocketTimeouts(SocketComponent owner) => _owner = owner;
    private TimeSpan? _connect = TimeSpan.FromSeconds(10), _close = TimeSpan.FromSeconds(5);
    private TimeSpan? _frame, _idle, _send;
    /// <summary>包含域名解析及所有候选地址的总时限。null 关闭附加超时。</summary>
    public TimeSpan? Connect
    {
        get => _connect;
        set
        {
            if (_owner is not (TcpClient or TcpAgent)) throw new InvalidOperationException("Connect timeout requires TcpClient or TcpAgent.");
            Set(ref _connect, value);
        }
    }
    /// <summary>从首字节到一条完整消息的最大时间，禁用时为 null。</summary>
    public TimeSpan? Frame
    {
        get => _frame;
        set
        {
            if (_owner is not TcpComponent) throw new InvalidOperationException("Frame timeout requires TCP framing.");
            Set(ref _frame, value);
        }
    }
    /// <summary>业务数据接收空闲期限。TCP 保活应答和本机发送不会重置该期限。</summary>
    public TimeSpan? ReceiveIdle
    {
        get => _idle;
        set
        {
            if (_owner is not (TcpComponent or UdpServer))
                throw new InvalidOperationException("ReceiveIdle requires TCP or UdpServer sessions.");
            Set(ref _idle, value);
        }
    }
    /// <summary>从请求受理到本机提交完成的期限，默认不额外限时。</summary>
    public TimeSpan? Send { get => _send; set => Set(ref _send, value); }
    /// <summary>关闭时等待已受理发送的期限，默认 5 秒。</summary>
    public TimeSpan? Close { get => _close; set => Set(ref _close, value); }

    private void Set(ref TimeSpan? field, TimeSpan? value)
    {
        if (value is { } t && (t.TotalMilliseconds < 1 || t.TotalMilliseconds > int.MaxValue))
            throw new ArgumentOutOfRangeException(nameof(value), "Timeout must be 1 ms to Int32.MaxValue ms, or null.");
        _owner.Set(ref field, value);
    }
}

/// <summary>系统套接字配置，默认由系统选择。</summary>
public sealed class SocketSettings
{
    private readonly SocketComponent _owner;
    internal SocketSettings(SocketComponent owner) => _owner = owner;
    private int? _receive, _send, _backlog;
    private int _acceptConcurrency = 16;
    /// <summary>系统收包缓冲区请求大小，单位字节。可用 GetSocketOptions 查询实际值。</summary>
    public int? ReceiveBufferSize { get => _receive; set => Set(ref _receive, value); }
    /// <summary>系统发包缓冲区请求大小，单位字节。</summary>
    public int? SendBufferSize { get => _send; set => Set(ref _send, value); }
    /// <summary>仅 TcpServer。内核待接入请求的排队上限，与已连接数量分开。</summary>
    public int? Backlog
    {
        get => _backlog;
        set
        {
            if (_owner is not TcpServer) throw new InvalidOperationException("Backlog requires TcpServer.");
            Set(ref _backlog, value);
        }
    }

    /// <summary>TcpServer 同时等待接入的操作数，默认 16。设为 1 可串行执行接入审核。取值 1 至 256。</summary>
    public int AcceptConcurrency
    {
        get => _acceptConcurrency;
        set
        {
            if (_owner is not TcpServer) throw new InvalidOperationException("AcceptConcurrency requires TcpServer.");
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 256);
            _owner.SetPositive(ref _acceptConcurrency, value);
        }
    }

    private void Set(ref int? field, int? value)
    {
        if (value is <= 0) throw new ArgumentOutOfRangeException(nameof(value));
        _owner.Set(ref field, value);
    }
}
