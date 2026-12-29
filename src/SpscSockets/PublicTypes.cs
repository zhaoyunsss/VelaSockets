namespace SpscSockets;

/// <summary>停止、启动中、运行中或停止中。</summary>
public enum ServiceState { Stopped, Starting, Running, Stopping }
/// <summary>默认不主动共享同一端点。显式共享依赖平台规则。</summary>
public enum ReuseAddressPolicy { Exclusive, ReuseAddress }
/// <summary>固定多播或 IPv4 广播目标。</summary>
public enum CastMode { Multicast, Broadcast }
/// <summary>TCP 字节流的消息分界方式。</summary>
public enum FrameMode { Raw, Lines, LengthPrefix, FixedSize }
/// <summary>连接或会话结束的原因。网络错误本身不足以判断设备已断电。</summary>
public enum CloseReason
{
    Stopped, Disconnected, PeerClosed, SocketError, ProtocolError,
    FrameTimeout, IdleTimeout, SendTimeout, CloseTimeout
}
/// <summary>发生故障的操作。</summary>
public enum Operation { Listen, Accept, Connect, Configure, Send, Receive, Callback, Shutdown }
/// <summary>跨平台故障分类。原生错误另见 SocketFailure.Code。</summary>
public enum FailureKind
{
    SocketError, NotConnected, QueueFull, TooLarge, InvalidFrame, IncompleteFrame,
    FrameTimeout, SendTimeout, ConnectTimeout, ConnectionLimit, Configuration,
    Canceled, HandlerError, Unexpected
}

/// <summary>TCP 的消息边界。默认 Raw。LengthPrefix 使用四字节大端正文长度。</summary>
public readonly record struct TcpFraming
{
    private TcpFraming(FrameMode mode, int size = 0) => (Mode, Size) = (mode, size);
    public FrameMode Mode { get; }
    public int Size { get; }
    /// <summary>原始流，不增加帧头，不保证每次回调正好是一条完整消息。</summary>
    public static TcpFraming Raw => default;
    /// <summary>按 LF 或 CRLF 接收，发送时追加 LF。正文不能包含换行。</summary>
    public static TcpFraming Lines => new(FrameMode.Lines);
    /// <summary>四字节大端长度前缀，只计正文的字节数。</summary>
    public static TcpFraming LengthPrefix => new(FrameMode.LengthPrefix);
    /// <summary>按给定的正整数字节数分帧。发送长度必须与该值相同。</summary>
    public static TcpFraming FixedSize(int bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        return new(FrameMode.FixedSize, bytes);
    }
}

/// <summary>群发被受理和拒绝的目标数量，实际发送结果由事件通知。</summary>
public readonly record struct SendAllResult(int Accepted, int Rejected);
/// <summary>本地发送成功。Bytes 为正文长度，RequestId 在组件内唯一。</summary>
public readonly struct SendInfo
{
    private readonly IPEndPoint? _remote;
    internal SendInfo(long id, long requestId, int bytes, IPEndPoint? remote) =>
        (ConnectionId, RequestId, Bytes, _remote) = (id, requestId, bytes, remote);
    public long ConnectionId { get; }
    public long RequestId { get; }
    public int Bytes { get; }
    public IPEndPoint? Remote => Copy(_remote);
}
/// <summary>一次关闭通知，保留连接 ID、业务对象与已知错误。</summary>
public readonly record struct CloseInfo(long ConnectionId, CloseReason Reason, IPEndPoint? Remote,
    object? Tag, Exception? Exception);
/// <summary>读取时的连接快照。尚未收到业务数据时 LastReceivedAt 为空。</summary>
public readonly record struct ConnectionInfo(long ConnectionId, IPEndPoint Local, IPEndPoint? Remote,
    string? Host, object? Tag, DateTimeOffset ConnectedAt, TimeSpan ConnectedFor,
    DateTimeOffset? LastReceivedAt, long PendingBytes, bool ReceivePaused);
/// <summary>当前加入的多播组和网卡。</summary>
public readonly record struct MulticastMembership(IPAddress Group, IPAddress? LocalAddress, int InterfaceIndex);
/// <summary>内核当前的实际选项。无法查询或不适用的可选项为空。</summary>
public readonly record struct SocketOptionsInfo(int ReceiveBufferSize, int SendBufferSize,
    bool ReuseAddress, bool DualMode, bool? NoDelay, bool? KeepAlive, TimeSpan? KeepAliveTime,
    TimeSpan? KeepAliveInterval, int? KeepAliveRetryCount, bool? ReusePort);

/// <summary>运行中的错误。尚未建立连接时 ConnectionId 可能为 0。系统错误保留原始异常。</summary>
public sealed record SocketFailure(Operation Operation, FailureKind Kind, string Message,
    long ConnectionId = 0, IPEndPoint? Remote = null, Exception? Exception = null,
    bool WillContinue = false, long RequestId = 0, string? Host = null, int? TargetPort = null, object? Tag = null)
{
    public SocketError? Code => (Exception as SocketException)?.SocketErrorCode;
    public int? NativeErrorCode => (Exception as SocketException)?.NativeErrorCode;
}

/// <summary>通信就绪。服务器与 Agent 可以在此事件内按 ID 发送。</summary>
public sealed class ConnectionEvent
{
    private readonly Peer _peer;
    internal ConnectionEvent(Peer peer) => _peer = peer;
    public long ConnectionId => _peer.Id;
    public IPEndPoint Local => Copy(_peer.Local);
    public IPEndPoint? Remote => Copy(_peer.Remote);
    public string? Host => _peer.Host;
    public object? Tag { get => _peer.Tag; set => _peer.Tag = value; }
}

/// <summary>接入审核。可设置 Tag，或在回调内调用 Reject 拒绝。</summary>
public sealed class AcceptEvent
{
    private readonly Peer _peer;
    internal AcceptEvent(Peer peer) => _peer = peer;
    public long ConnectionId => _peer.Id;
    public IPEndPoint Local => Copy(_peer.Local);
    public IPEndPoint Remote => Copy(_peer.Remote!);
    public object? Tag { get => _peer.Tag; set => _peer.Tag = value; }
    public bool Rejected { get; private set; }
    public void Reject() => Rejected = true;
}

/// <summary>启动监听或发起连接之前的通知。</summary>
public readonly record struct PrepareEvent(long ConnectionId, string Address, int Port, object? Tag);

/// <summary>同步接收回调。跨线程或异步保留数据请先调用 message.Data.ToArray()。</summary>
public delegate void ReceiveHandler(ReceivedMessage message);

/// <summary>借用本次接收的有效字节。仅在当前回调内有效，Reply 始终回复实际来源。</summary>
public readonly ref struct ReceivedMessage
{
    private readonly Peer _peer;
    private readonly IPEndPoint _remote;
    private readonly IPAddress? _destination;
    private readonly ref bool _handled;
    internal ReceivedMessage(Peer peer, ReadOnlySpan<byte> data, IPEndPoint remote,
        IPAddress? destination, int index, ref bool handled)
    {
        _peer = peer;
        Data = data;
        _remote = remote;
        _destination = destination;
        InterfaceIndex = index;
        _handled = ref handled;
    }

    public long ConnectionId => _peer.Id;
    public object? Tag => _peer.Tag;
    public IPEndPoint Remote => Copy(_remote);
    /// <summary>UDP 数据报的目的地址，用于区分多播组。无法取得时为空。</summary>
    public IPAddress? Destination => CopyAddress(_destination);
    /// <summary>UDP 数据报进入的网卡索引，未知时为 0。</summary>
    public int InterfaceIndex { get; }
    /// <summary>只读正文，仅在同步接收回调内有效。</summary>
    public ReadOnlySpan<byte> Data { get; }
    /// <summary>按 UTF-8 解码正文。原始 TCP 片段可能只包含部分字符。</summary>
    public string Text => Encoding.UTF8.GetString(Data);
    /// <summary>按指定编码解码本次正文，不改变后续消息的默认编码。</summary>
    public string GetText(Encoding encoding) => encoding.GetString(Data);
    /// <summary>设为 true 后跳过本条消息剩余的订阅者。</summary>
    public bool Handled { get => _handled; set => _handled = value; }
    /// <summary>把字节正文回复给本次消息的来源。返回 true 表示受理。</summary>
    public bool Reply(ReadOnlySpan<byte> data) => _peer.Sender.Submit(new Payload(data), _remote);
    /// <summary>把文本回复给本次消息的来源，省略编码时使用 UTF-8。</summary>
    public bool Reply(string text, Encoding? encoding = null) =>
        _peer.Sender.Submit(new Payload(text, encoding), _remote);
}
