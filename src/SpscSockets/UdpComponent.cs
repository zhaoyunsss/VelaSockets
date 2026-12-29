namespace SpscSockets;

/// <summary>按完整数据报交付。零长度数据报有效，超长报文整包丢弃并报告。</summary>
public abstract class UdpComponent : SocketComponent
{
    private int _maxDatagramSize = 65_507;
    private volatile Peer? _transport;
    private protected Peer? Transport => _transport;
    private protected virtual bool IsSendOnly => false;
    private protected UdpComponent() { }

    /// <summary>正文最长字节数。超长报文不交付部分数据，默认 65,507 字节。</summary>
    public int MaxDatagramSize
    {
        get => _maxDatagramSize;
        set
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 65_527);
            SetPositive(ref _maxDatagramSize, value);
        }
    }

    /// <summary>查询实际本地端点，监听端口为 0 时可用来获得系统分配的端口。</summary>
    public IPEndPoint? GetLocalAddress() => Copy(_transport?.Local);
    /// <summary>等待本地发送队列清空，取消等待不会取消已受理的发送。</summary>
    public Task WaitForSendIdleAsync(CancellationToken cancellationToken = default) =>
        this is UdpServer server ? server.WaitForSessionsAsync(cancellationToken)
            : _transport?.Sender.WaitForIdleAsync(cancellationToken) ?? Task.CompletedTask;
    /// <summary>读取实际套接字配置，连接不存在时返回 null。</summary>
    public SocketOptionsInfo? GetSocketOptions() => _transport is { } peer ? SocketFactory.Inspect(peer.Socket) : null;

    private protected void Open(bool dual = false, CastMode? mode = null, string? castAddress = null, int castPort = 0)
    {
        var run = BeginStart();
        Socket? socket = null;
        Peer peer;
        try
        {
            bool client = this is UdpClient or UdpCast;
            bool sendOnly = IsSendOnly;
            var target = client ? Address : castAddress;
            IPAddress? ip = null;
            if (target != null)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(target);
                if (!IPAddress.TryParse(target, out ip))
                {
                    if (this is not UdpClient udp) throw new ArgumentException("A cast target must be an IP address.");
                    var family = string.IsNullOrEmpty(udp.BindAddress) ? AddressFamily.Unspecified : BindIp(udp.BindAddress).AddressFamily;
                    ip = Dns.GetHostAddresses(target).FirstOrDefault(a =>
                        family == AddressFamily.Unspecified || a.AddressFamily == family)
                        ?? throw new SocketException((int)SocketError.AddressFamilyNotSupported);
                }
            }

            if (mode == CastMode.Multicast && (ip == null || !IsMulticast(ip)))
                throw new ArgumentException("Expected an IP multicast group.");
            if (mode == CastMode.Broadcast && ip?.AddressFamily != AddressFamily.InterNetwork)
                throw new NotSupportedException("Broadcast requires IPv4.");
            if (client) CheckPort(Port);
            int localPort = this switch
            {
                UdpClient c => c.BindPort,
                UdpCast c => c.BindPort ?? (sendOnly ? 0 : Port),
                _ => Port
            };
            string? bind = this switch
            {
                UdpClient c => c.BindAddress,
                UdpCast c => c.BindAddress,
                _ => Address
            };
            var local = BindIp(bind, dual ? AddressFamily.InterNetworkV6 : ip?.AddressFamily ?? AddressFamily.InterNetwork);
            if (dual && !local.Equals(IPAddress.IPv6Any)) throw new ArgumentException("DualMode requires ::.");
            if (ip != null && local.AddressFamily != ip.AddressFamily)
                throw new ArgumentException("Local address and target must have the same family.");
            var id = client ? NextId() : 0;
            Prepare(new(id, client ? Address : local.ToString(), client ? Port : localPort, null));

            socket = SocketFactory.Create(this, local.AddressFamily, false, dual);
            if (this is UdpCastComponent cast) cast.ConfigureCast(socket, mode);
            socket.Bind(new IPEndPoint(local, localPort));
            IPEndPoint? remote = ip == null ? null : new(ip, client ? Port :
                castPort == 0 ? ((IPEndPoint)socket.LocalEndPoint!).Port : CheckPort(castPort));
            if (this is UdpClient) socket.Connect(remote!);
            if (mode == CastMode.Multicast && !sendOnly)
                ((UdpCastComponent)this).JoinDefault(socket, ip!);

            if (Timeouts.Send == null) socket.Blocking = false;
            peer = new Peer(run, socket, id, remote, target);
            _transport = peer;
            Publish(run);
        }
        catch
        {
            _transport = null;
            socket?.Dispose();
            if (this is UdpCastComponent cast) cast.ClearMemberships();
            run.FailStart();
            throw;
        }

        Connected(peer);
        _ = ProcessAsync(peer);
    }

    private protected abstract void Prepare(PrepareEvent args);
    private protected virtual void Connected(Peer peer) { }

    private async Task ProcessAsync(Peer peer)
    {
        var run = peer.Run;
        var reason = CloseReason.Stopped;
        Exception? error = null;
        try
        {
            if (this is UdpServer server) server.StartExpiry(run);
            if (IsSendOnly)
                await Task.Delay(Timeout.Infinite, run.Token).ConfigureAwait(false);
            else
            {
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                // A spare byte distinguishes a legal maximum-size datagram from
                // truncation on systems that return a short success.
                byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxDatagramSize + 1);
                try
                {
                    var memory = buffer.AsMemory(0, MaxDatagramSize + 1);
                    if (this is UdpClient) await ReceiveConnectedAsync(peer, memory).ConfigureAwait(false);
                    else await ReceiveLoopAsync(peer, memory).ConfigureAwait(false);
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
        }
        catch (Exception ex)
        {
            if (!run.Stopping)
            {
                reason = CloseReason.SocketError;
                error = ex;
                ReceiveFailed(new(Operation.Receive, Classify(ex), ex.Message, peer.Id, Copy(peer.Remote), ex));
            }
        }
        finally
        {
            RequestStop(run);
            if (this is UdpServer server) await server.CloseSessionsAsync().ConfigureAwait(false);
            if (!await peer.Sender.DrainAsync().ConfigureAwait(false)) reason = CloseReason.CloseTimeout;
            _transport = null;
            if (this is UdpCastComponent cast) cast.ClearMemberships();
            peer.Socket.Dispose();
            if (this is UdpClient or UdpCast) Closed(peer, reason, error);
            run.Release();
        }
    }

    // A connected UDP socket always reports the same peer. No address
    // serialization, multicast filtering or session lookup is necessary.
    private async Task ReceiveConnectedAsync(Peer peer, Memory<byte> memory)
    {
        var socket = peer.Socket;
        var token = peer.Run.Token;
        var remote = peer.Remote!;
        while (!token.IsCancellationRequested)
        {
            int count;
            try { count = await socket.ReceiveAsync(memory, SocketFlags.None, token).ConfigureAwait(false); }
            catch (SocketException ex) when (Recoverable(ex.SocketErrorCode))
            {
                if (token.IsCancellationRequested) return;
                ReportDatagramError(peer.Id, remote, ex);
                continue;
            }
            if (token.IsCancellationRequested) return;
            if (count >= memory.Length) ReportOversize(peer.Id, remote);
            else Deliver(peer, memory.Span[..count], remote);
        }
    }

    private async Task ReceiveLoopAsync(Peer peer, Memory<byte> memory)
    {
        var socket = peer.Socket;
        var token = peer.Run.Token;
        var cast = this as UdpCastComponent;
        bool withInfo = cast?.PacketInfo ?? false;
        var any = new IPEndPoint(Any(socket.AddressFamily), 0);
        var address = any.Serialize();
        SocketAddress? previous = null;
        IPEndPoint? lastSender = null;
        while (!token.IsCancellationRequested)
        {
            int count;
            IPEndPoint remote;
            IPAddress? destination = null;
            int index = 0;
            try
            {
                if (withInfo)
                {
                    var result = await socket.ReceiveMessageFromAsync(memory, SocketFlags.None, any, token).ConfigureAwait(false);
                    remote = (IPEndPoint)result.RemoteEndPoint;
                    count = (result.SocketFlags & SocketFlags.Truncated) != 0 ? memory.Length : result.ReceivedBytes;
                    destination = result.PacketInformation.Address;
                    index = result.PacketInformation.Interface;
                    if (destination != null && IsMulticast(destination) && !cast!.Joined(destination)) continue;
                }
                else
                {
                    count = await socket.ReceiveFromAsync(memory, SocketFlags.None, address, token).ConfigureAwait(false);
                    if (previous == null || !address.Equals(previous))
                    {
                        lastSender = (IPEndPoint)any.Create(address);
                        previous = lastSender.Serialize();
                    }
                    remote = lastSender!;
                }
            }
            catch (SocketException ex) when (Recoverable(ex.SocketErrorCode))
            {
                if (token.IsCancellationRequested) return;
                ReportDatagramError(peer.Id, null, ex);
                continue;
            }
            if (token.IsCancellationRequested) return;
            if (count >= memory.Length) ReportOversize(peer.Id, remote);
            else if (this is UdpServer server) server.Dispatch(peer, remote, memory.Span[..count]);
            else Deliver(peer, memory.Span[..count], remote, destination, index);
        }
    }

    private static bool Recoverable(SocketError code) => code is SocketError.MessageSize or
        SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.NetworkReset
        or SocketError.HostUnreachable or SocketError.NetworkUnreachable;

    private void ReportDatagramError(long id, IPEndPoint? remote, SocketException ex) =>
        ReceiveFailed(new(Operation.Receive, ex.SocketErrorCode == SocketError.MessageSize ?
            FailureKind.TooLarge : FailureKind.SocketError, ex.Message, id, Copy(remote), ex, true));

    private void ReportOversize(long id, IPEndPoint remote) =>
        ReceiveFailed(new(Operation.Receive, FailureKind.TooLarge, "Datagram exceeds MaxDatagramSize.",
            id, Copy(remote), WillContinue: true));
}
