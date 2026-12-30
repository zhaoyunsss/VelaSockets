namespace VelaSockets.LanBench;

internal sealed record Sample(string Case, string Engine, int Round, long Attempts, long Confirmed, long Bytes,
    double Seconds, double P50Ms, double P95Ms, double P99Ms, long Late)
{
    public long TimedOut => Attempts - Confirmed;
    public double OperationsPerSecond => Confirmed / Seconds;
    public double Mbps => Bytes * 8 / Seconds / 1_000_000;
}

internal static class Driver
{
    internal static void Run(Control wire, string path)
    {
        var plan = wire.ReadPlan();
        var start = DateTimeOffset.UtcNow;
        var data = TestData(plan);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var samples = new List<Sample>();
        var report = new { Started = start, Driver = HostInfo.Current, Plan = plan, Samples = samples };
        var json = new JsonSerializerOptions { WriteIndented = true };
        foreach (var trial in plan.Trials())
        {
            int port = CheckedPort(wire.ReadInt());
            using var client = new ProbeClient(trial, wire.Local, wire.Remote, port, data);
            wire.WriteInt(client.Port);
            client.Phase(wire, plan.WarmupMs, warmup: true);
            var sample = client.Phase(wire, plan.DurationMs, warmup: false);
            samples.Add(sample);
            Console.WriteLine($"{sample.Case,-12} {sample.Round,2} {sample.Engine,-12} " +
                $"{sample.OperationsPerSecond,9:F1} ops/s {sample.Mbps,8:F2} Mb/s " +
                $"p50 {sample.P50Ms:F2} p99 {sample.P99Ms:F2} ms missed {sample.TimedOut}/{sample.Attempts}");
            File.WriteAllText(path, JsonSerializer.Serialize(report, json));
        }
        wire.WriteInt(End);
    }
}

internal sealed class ProbeClient : IDisposable
{
    private const int UdpTimeoutMs = 300;
    private readonly Trial _trial;
    private readonly Scenario _case;
    private readonly Socket? _socket;
    private readonly TcpClient? _tcp;
    private readonly UdpClient? _udp;
    private readonly byte[] _data, _tx, _rx;
    private readonly TransferCheck _check;
    private readonly AutoResetEvent _ready = new(false);
    private readonly object _gate = new();
    private readonly long[] _delays = new long[65536];
    private Exception? _failure;
    private int _filled;
    private long _sequence, _late;
    private bool _waiting;
    internal int Port { get; }

    internal ProbeClient(Trial trial, IPAddress local, IPAddress host, int port, byte[] data)
    {
        _trial = trial;
        _case = trial.Case;
        _data = data;
        _check = new(data);
        _tx = new byte[_case.Size];
        _rx = new byte[_case.Size];
        new Random(411).NextBytes(_tx);
        if (!trial.LibraryClient)
        {
            _socket = _case.Datagram ? Udp() : Tcp();
            _socket.Bind(new IPEndPoint(local, 0));
            _socket.ConnectAsync(host, port).WaitAsync(Deadline).GetAwaiter().GetResult();
            if (_case.Datagram) _socket.ReceiveTimeout = UdpTimeoutMs;
            Port = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        }
        else if (_case.Datagram)
        {
            _udp = new UdpClient(host.ToString(), port) { BindAddress = local.ToString() };
            _udp.OnReceive += OnMessage;
            _udp.OnError += Error;
            _udp.Connect();
            Port = _udp.GetLocalAddress()!.Port;
        }
        else
        {
            _tcp = new TcpClient(host.ToString(), port)
            {
                BindAddress = local.ToString(), NoDelay = true,
                Framing = _case.Text ? TcpFraming.LengthPrefix : TcpFraming.Raw
            };
            _tcp.OnReceive += OnMessage;
            _tcp.OnError += Error;
            _tcp.Connect();
            Port = _tcp.GetLocalAddress()!.Port;
        }
    }

    internal Sample Phase(Control wire, int duration, bool warmup)
    {
        wire.Expect(Ready);
        wire.WriteInt(Go);
        long start = Stopwatch.GetTimestamp(), attempted = 0, confirmed = 0;
        long lateBefore = Interlocked.Read(ref _late);
        if (_case.Transfer)
        {
            int begin = warmup ? 0 : WarmBytes;
            int end = warmup ? WarmBytes : _data.Length;
            Transfer(begin, end, warmup);
            if (_case.Upload) wire.Expect(Received);
            attempted = confirmed = (end - begin) / BlockBytes;
        }
        else
        {
            long until = start + (long)duration * Stopwatch.Frequency / 1000;
            do
            {
                long sequence = Interlocked.Increment(ref _sequence);
                string? text = null;
                if (_case.Text)
                {
                    text = $"{sequence:D12}中文消息中文消息中文消息中文消息";
                    int len = Encoding.UTF8.GetBytes(text, _tx.AsSpan(4));
                    BinaryPrimitives.WriteInt32BigEndian(_tx, len);
                }
                else BinaryPrimitives.WriteInt64LittleEndian(_tx, sequence);
                attempted++;
                long sent = Stopwatch.GetTimestamp();
                if (!Exchange(text)) continue;
                long elapsed = Stopwatch.GetTimestamp() - sent;
                if (!_tx.AsSpan().SequenceEqual(_rx)) throw new IOException("Echo payload mismatch.");
                _delays[(int)(confirmed++ % _delays.Length)] = elapsed;
            } while (Stopwatch.GetTimestamp() < until);
        }
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        if (Volatile.Read(ref _failure) is { } failure) throw failure;
        wire.WriteInt(Done);
        wire.Expect(Done);
        var sorted = _case.Transfer ? [] : _delays.Take((int)Math.Min(confirmed, _delays.Length)).Order().ToArray();
        double Quantile(double p) => sorted.Length == 0 ? 0 : 1000d * sorted[(int)((sorted.Length - 1) * p)] / Stopwatch.Frequency;
        return new(_case.Name, _trial.Engine, _trial.Round, attempted, confirmed, confirmed * _case.Size, seconds,
            Quantile(.50), Quantile(.95), Quantile(.99), Interlocked.Read(ref _late) - lateBefore);
    }

    private void Error(SocketFailure error)
    {
        var ex = error.Exception ?? new IOException(error.Message);
        Volatile.Write(ref _failure, ex);
        _check.Fail(ex);
        _ready.Set();
    }

    private void OnMessage(ReceivedMessage m)
    {
        if (_case.Download) { _check.Append(m.Data); return; }
        if (_case.Datagram)
        {
            lock (_gate)
            {
                if (m.Data.Length != _case.Size) throw new IOException("Unexpected datagram size.");
                if (!_waiting || BinaryPrimitives.ReadInt64LittleEndian(m.Data) != Interlocked.Read(ref _sequence))
                {
                    Interlocked.Increment(ref _late);
                    return;
                }
                m.Data.CopyTo(_rx);
                _waiting = false;
                _ready.Set();
            }
        }
        else
        {
            if (_case.Text)
            {
                BinaryPrimitives.WriteInt32BigEndian(_rx, m.Data.Length);
                _filled = 4;
            }
            m.Data.CopyTo(_rx.AsSpan(_filled));
            _filled += m.Data.Length;
            if (_filled == _rx.Length) _ready.Set();
        }
    }

    private bool Exchange(string? text)
    {
        if (_socket != null)
        {
            if (_case.Datagram)
            {
                if (_socket.Send(_tx) != _tx.Length) throw new IOException("Short datagram.");
                var started = Stopwatch.GetTimestamp();
                do
                {
                    try
                    {
                        if (_socket.Receive(_rx) != _rx.Length) throw new IOException("Unexpected datagram size.");
                    }
                    catch (SocketException ex) when (ex.SocketErrorCode is SocketError.TimedOut or SocketError.WouldBlock)
                    {
                        return false;
                    }
                    if (BinaryPrimitives.ReadInt64LittleEndian(_rx) == _sequence) return true;
                    Interlocked.Increment(ref _late);
                } while (Stopwatch.GetElapsedTime(started).TotalMilliseconds < UdpTimeoutMs);
                return false;
            }
            Write(_socket, _tx);
            Read(_socket, _rx);
            return true;
        }
        if (_udp != null)
        {
            lock (_gate) { _ready.Reset(); _waiting = true; }
            if (!_udp.Send(_tx)) throw new IOException("Datagram rejected.");
            bool success = _ready.WaitOne(UdpTimeoutMs);
            lock (_gate) _waiting = false;
            if (Volatile.Read(ref _failure) is { } error) throw error;
            return success;
        }
        _filled = 0;
        if (!(text == null ? _tcp!.Send(_tx) : _tcp!.Send(text))) throw new IOException("TCP send rejected.");
        if (!_ready.WaitOne(Deadline)) throw new TimeoutException("TCP response timeout.");
        if (Volatile.Read(ref _failure) is { } ex2) throw ex2;
        return true;
    }

    private void Transfer(int begin, int end, bool warmup)
    {
        if (_case.Download && _tcp != null) { _check.Wait(warmup); return; }
        for (int offset = begin; offset < end; offset += BlockBytes)
        {
            var block = _data.AsSpan(offset, BlockBytes);
            if (_case.Download)
            {
                Read(_socket!, _rx);
                if (!_rx.AsSpan().SequenceEqual(block)) throw new IOException("Download payload mismatch.");
            }
            else if (_tcp != null)
            {
                if (_tcp.PendingBytes > _tcp.Limits.MaxPendingBytes - BlockBytes)
                    _tcp.WaitForSendIdleAsync().WaitAsync(Deadline).GetAwaiter().GetResult();
                if (!_tcp.Send(block)) throw new IOException("Upload rejected.");
            }
            else Write(_socket!, block);
        }
        if (_tcp != null) _tcp.WaitForSendIdleAsync().WaitAsync(Deadline).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _socket?.Dispose();
        _tcp?.StopAsync().WaitAsync(Deadline).GetAwaiter().GetResult();
        _udp?.StopAsync().WaitAsync(Deadline).GetAwaiter().GetResult();
        _ready.Dispose();
    }
}
