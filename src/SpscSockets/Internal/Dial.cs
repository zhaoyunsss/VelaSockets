namespace SpscSockets.Internal;

/// <summary>Resolve once per attempt. A single budget covers DNS and all candidate addresses.</summary>
internal sealed class Dial
{
    private readonly ComponentRun _run;
    private readonly string _host;
    private readonly int _port;
    private readonly IPAddress? _literal;
    private readonly IPEndPoint? _bind;
    private readonly long _started = Stopwatch.GetTimestamp();
    private Socket? _reserved;

    internal Dial(ComponentRun run, string host, int port, string? bindAddress, int bindPort)
    {
        _run = run;
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        _host = host;
        _port = CheckPort(port);
        IPAddress.TryParse(host, out _literal);
        CheckPort(bindPort, true);
        if (!string.IsNullOrWhiteSpace(bindAddress) || bindPort != 0)
        {
            var address = BindIp(bindAddress, _literal?.AddressFamily ?? AddressFamily.InterNetwork);
            if (_literal is not null && address.AddressFamily != _literal.AddressFamily)
                throw new ArgumentException("BindAddress and destination must use the same address family.");
            _bind = new(address, bindPort);
            // Reserve an explicitly selected source port before accepting the Agent request.
            _reserved = Create(address.AddressFamily);
        }
    }

    private Socket Create(AddressFamily family)
    {
        var socket = SocketFactory.Create(_run.Owner, family, true);
        try
        {
            if (_bind != null) socket.Bind(_bind);
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    internal async ValueTask<Socket> ConnectAsync(CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_run.Token, cancellation);
        try
        {
            if (_run.Owner.Timeouts.Connect is { } timeout)
            {
                var left = timeout - Stopwatch.GetElapsedTime(_started);
                if (left <= TimeSpan.Zero) throw new TimeoutException($"Connect to {_host}:{_port} timed out.");
                deadline.CancelAfter(left);
            }
            var token = deadline.Token;
            IPAddress[] addresses = _literal != null ? [_literal] :
                await Dns.GetHostAddressesAsync(_host, token).ConfigureAwait(false);
            SocketException? last = null;
            foreach (var ip in addresses)
            {
                token.ThrowIfCancellationRequested();
                if (_bind is not null && ip.AddressFamily != _bind.AddressFamily) continue;
                if (ip.AddressFamily == AddressFamily.InterNetworkV6 && !Socket.OSSupportsIPv6) continue;
                var candidate = _reserved ?? Create(ip.AddressFamily);
                _reserved = null;
                try
                {
                    await candidate.ConnectAsync(new IPEndPoint(ip, _port), token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    return candidate;
                }
                catch (SocketException ex) { candidate.Dispose(); last = ex; }
                catch { candidate.Dispose(); throw; }
            }
            token.ThrowIfCancellationRequested();
            throw last ?? new SocketException((int)SocketError.AddressFamilyNotSupported);
        }
        catch (OperationCanceledException ex) when (!_run.Stopping && !cancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"Connect to {_host}:{_port} timed out.", ex);
        }
        finally { _reserved?.Dispose(); }
    }
}
