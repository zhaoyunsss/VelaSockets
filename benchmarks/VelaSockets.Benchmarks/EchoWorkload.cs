using System.Text;

namespace VelaSockets.Benchmarks;

/// <summary>Only the responder changes. The same independent, blocking Socket driver
/// verifies every byte, including a per-exchange sequence number.</summary>
internal sealed class EchoWorkload : IWorkload
{
    private sealed class Driver(Socket socket, Scenario scenario)
    {
        internal readonly long[] Latency = new long[262144];
        internal int Samples;
        internal readonly Socket Socket = socket;
        private readonly byte[] _tx = new byte[scenario.Size * scenario.Window];
        private readonly byte[] _rx = new byte[scenario.Size * scenario.Window];

        internal long Run(long deadline)
        {
            if (scenario.Text)
            {
                "UDP "u8.CopyTo(_tx);
                "中文消息中文消息中文消息中文消息"u8.CopyTo(_tx.AsSpan(16));
            }
            if (scenario.Prefix) BinaryPrimitives.WriteInt32BigEndian(_tx, scenario.Size - 4);
            long count = 0;
            long now;
            do
            {
                ++count;
                if (scenario.Text)
                {
                    if (!count.TryFormat(_tx.AsSpan(4, 12), out _, "D12"))
                        throw new InvalidOperationException("Sequence number overflow.");
                }
                else BinaryPrimitives.WriteInt64LittleEndian(_tx.AsSpan(4), count);
                long start = Stopwatch.GetTimestamp();
                if (scenario.Datagram)
                {
                    if (Socket.Send(_tx) != _tx.Length || Socket.Receive(_rx) != _rx.Length)
                        throw new IOException("Short datagram.");
                }
                else
                {
                    for (int i = 0; i < _tx.Length; i += scenario.Size) Write(Socket, _tx.AsSpan(i, scenario.Size));
                    Read(Socket, _rx);
                }
                now = Stopwatch.GetTimestamp();
                Latency[Samples++ & (Latency.Length - 1)] = now - start;
                if (!_rx.AsSpan().SequenceEqual(_tx)) throw new IOException("Echo mismatch.");
            } while (now < deadline);
            return count * scenario.Window;
        }
    }

    private readonly List<Driver> _drivers = [];
    private readonly List<(Socket socket, Task work)> _native = [];
    private readonly SocketComponent? _component;
    private Exception? _error;

    internal EchoWorkload(Scenario scenario, bool wrapper)
    {
        if (scenario.Datagram)
        {
            var driver = Udp();
            driver.Bind(Local);
            if (wrapper)
            {
                if (scenario.Mode == Mode.Session)
                {
                    var server = new UdpServer(Host, 0);
                    Setup(server, scenario.Text);
                    _component = server;
                    server.Start();
                    driver.Connect(server.GetLocalAddress()!);
                }
                else if (scenario.Mode == Mode.Connected)
                {
                    var c = new UdpClient(Host, ((IPEndPoint)driver.LocalEndPoint!).Port) { BindAddress = BindHost };
                    Setup(c, scenario.Text);
                    _component = c;
                    c.Connect();
                    driver.Connect(c.GetLocalAddress()!);
                }
                else
                {
                    var node = new UdpNode(Host, 0) { ReceivePacketInformation = scenario.Mode is Mode.Node or Mode.UdpText };
                    Setup(node, scenario.Text);
                    _component = node;
                    node.Start();
                    driver.Connect(node.GetLocalAddress()!);
                }
            }
            else
            {
                var responder = Udp();
                if (scenario.Mode is Mode.Node or Mode.UdpText)
                    responder.SetSocketOption(Local.AddressFamily == AddressFamily.InterNetwork
                        ? SocketOptionLevel.IP : SocketOptionLevel.IPv6, SocketOptionName.PacketInformation, true);
                responder.Bind(Local);
                if (scenario.Mode == Mode.Connected) responder.Connect(driver.LocalEndPoint!);
                driver.Connect(responder.LocalEndPoint!);
                if (MatchSend) responder.Blocking = false;
                _native.Add((responder, NativeUdpAsync(responder, scenario.Mode)));
            }
            _drivers.Add(new(driver, scenario));
        }
        else if (wrapper)
        {
            var server = new TcpServer(Host, 0)
            {
                NoDelay = true,
                ReadBufferSize = ReadSize,
                Framing = scenario.Prefix ? TcpFraming.LengthPrefix : TcpFraming.Raw
            };
            _component = server;
            Setup(server, scenario.Text);
            server.Start();
            for (int i = 0; i < scenario.Clients; i++)
            {
                var driver = TcpDriver();
                driver.Connect(server.GetLocalAddress()!);
                _drivers.Add(new(driver, scenario));
            }
        }
        else
        {
            for (int i = 0; i < scenario.Clients; i++)
            {
                var (driver, responder) = Pair();
                bool direct = MatchSend;
                if (direct) responder.Blocking = false;
                _native.Add((responder, scenario.Text ? NativeTextAsync(responder, direct) : NativeTcpAsync(responder, direct)));
                _drivers.Add(new(driver, scenario));
            }
        }
        foreach (var driver in _drivers)
            driver.Socket.ReceiveTimeout = driver.Socket.SendTimeout = 5000;
    }

    private void Setup(SocketComponent component, bool text)
    {
        if (text) component.OnReceive += static msg => msg.Reply(msg.Text);
        else component.OnReceive += static msg => msg.Reply(msg.Data);
        component.OnError += e => Volatile.Write(ref _error, e.Exception ?? new IOException(e.Message));
    }

    private static int TryWriteTcp(Socket socket, ReadOnlySpan<byte> data)
    {
        int sent = socket.Send(data, SocketFlags.None, out var error);
        if (error == SocketError.WouldBlock) return 0;
        if (error != SocketError.Success) throw new SocketException((int)error);
        return sent > 0 ? sent : throw new EndOfStreamException();
    }

    private static async Task NativeTcpAsync(Socket socket, bool direct)
    {
        byte[] buffer = new byte[ReadSize];
        while (true)
        {
            int count = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None).ConfigureAwait(false);
            if (count == 0) return;
            var data = buffer.AsMemory(0, count);
            if (direct)
            {
                int sent = TryWriteTcp(socket, data.Span);
                if (sent == count) continue;
                data = data[sent..];
            }
            do
            {
                int sent = await socket.SendAsync(data, SocketFlags.None).ConfigureAwait(false);
                if (sent == 0) throw new EndOfStreamException();
                data = data[sent..];
            } while (!data.IsEmpty);
        }
    }

    private static async Task NativeTextAsync(Socket socket, bool direct)
    {
        // One complete message per round trip. The native implementation
        // knows the exact wire size but still checks the agreed byte prefix.
        var bytes = new byte[64];
        while (true)
        {
            int filled = 0;
            while (filled < bytes.Length)
            {
                int read = await socket.ReceiveAsync(bytes.AsMemory(filled), SocketFlags.None).ConfigureAwait(false);
                if (read == 0) return;
                filled += read;
            }
            if (BinaryPrimitives.ReadInt32BigEndian(bytes) != 60) throw new IOException("Invalid prefix.");
            var text = Encoding.UTF8.GetString(bytes.AsSpan(4));
            int encoded = Encoding.UTF8.GetBytes(text, bytes.AsSpan(4));
            BinaryPrimitives.WriteInt32BigEndian(bytes, encoded);
            int sent = direct ? TryWriteTcp(socket, bytes.AsSpan(0, encoded + 4)) : 0;
            while (sent < encoded + 4)
            {
                int size = await socket.SendAsync(bytes.AsMemory(sent, encoded + 4 - sent), SocketFlags.None).ConfigureAwait(false);
                if (size == 0) throw new EndOfStreamException();
                sent += size;
            }
        }
    }

    private static async Task NativeUdpAsync(Socket socket, Mode mode)
    {
        Memory<byte> buffer = new byte[65508];
        var address = Local.Serialize();
        EndPoint? previous = null;
        SocketAddress? cached = null;
        bool direct = MatchSend;
        while (true)
        {
            if (mode == Mode.Connected)
            {
                int received = await socket.ReceiveAsync(buffer, SocketFlags.None).ConfigureAwait(false);
                if (direct)
                {
                    int sent = socket.Send(buffer.Span[..received], SocketFlags.None, out var error);
                    if (error == SocketError.Success)
                    {
                        if (sent != received) throw new IOException("Short datagram.");
                        continue;
                    }
                    if (error != SocketError.WouldBlock) throw new SocketException((int)error);
                }
                if (await socket.SendAsync(buffer[..received], SocketFlags.None).ConfigureAwait(false) != received)
                    throw new IOException("Short datagram.");
            }
            else if (mode is Mode.Node or Mode.UdpText)
            {
                var msg = await socket.ReceiveMessageFromAsync(buffer, SocketFlags.None, Local).ConfigureAwait(false);
                int length = msg.ReceivedBytes;
                if (mode == Mode.UdpText)
                {
                    string text = Encoding.UTF8.GetString(buffer.Span[..length]);
                    length = Encoding.UTF8.GetBytes(text, buffer.Span);
                }
                if (direct)
                {
                    if (!msg.RemoteEndPoint.Equals(previous))
                    {
                        previous = msg.RemoteEndPoint;
                        cached = previous.Serialize();
                    }
                    if (TryWriteDatagram(socket, buffer.Span[..length], cached!)) continue;
                }
                if (await socket.SendToAsync(buffer[..length], SocketFlags.None, msg.RemoteEndPoint).ConfigureAwait(false) != length)
                    throw new IOException("Short datagram.");
            }
            else
            {
                int count = await socket.ReceiveFromAsync(buffer, SocketFlags.None, address).ConfigureAwait(false);
                if (direct && TryWriteDatagram(socket, buffer.Span[..count], address)) continue;
                if (await socket.SendToAsync(buffer[..count], SocketFlags.None, address).ConfigureAwait(false) != count)
                    throw new IOException("Short datagram.");
            }
        }
    }

    private static bool TryWriteDatagram(Socket socket, ReadOnlySpan<byte> data, SocketAddress address)
    {
        try
        {
            if (socket.SendTo(data, SocketFlags.None, address) != data.Length) throw new IOException("Short datagram.");
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock) { return false; }
    }

    public long Run(int ms)
    {
        var until = Deadline(ms);
        long count;
        if (_drivers.Count == 1) count = _drivers[0].Run(until);
        else
        {
            var tasks = _drivers.Select(d => Task.Factory.StartNew(() => d.Run(until),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            count = Task.WhenAll(tasks).WaitAsync(TimeSpan.FromMilliseconds(ms + 10000)).GetAwaiter().GetResult().Sum();
        }
        if (Volatile.Read(ref _error) is { } error) throw error;
        return count;
    }

    public void Clear() { foreach (var driver in _drivers) driver.Samples = 0; }

    public (double, double, double) Percentiles()
    {
        var values = _drivers.SelectMany(d => d.Latency.Take(Math.Min(d.Samples, d.Latency.Length))).Order().ToArray();
        double Percentile(double p) => values[(int)((values.Length - 1) * p)] * 1e6 / Stopwatch.Frequency;
        return (Percentile(.50), Percentile(.95), Percentile(.99));
    }

    public void Dispose()
    {
        _component?.StopAsync().WaitAsync(Helpers.Timeout).GetAwaiter().GetResult();
        foreach (var driver in _drivers) driver.Socket.Dispose();
        foreach (var (socket, work) in _native)
        {
            socket.Dispose();
            try { work.WaitAsync(Helpers.Timeout).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }
    }
}
