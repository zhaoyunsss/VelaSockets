namespace VelaSockets.Benchmarks;

/// <summary>Measure a broadcast only after all receivers verified its sequence and payload.</summary>
internal sealed class FanOutWorkload : IWorkload
{
    private readonly TcpServer? _server;
    private readonly Socket[] _peers, _sinks;
    private readonly byte[] _tx, _rx;
    private readonly long[] _latency = new long[262144];
    private int _samples;
    private Exception? _failure;

    internal FanOutWorkload(Scenario scenario, bool wrapper)
    {
        _tx = new byte[scenario.Size];
        new Random(31415).NextBytes(_tx);
        _rx = new byte[scenario.Size];
        _sinks = new Socket[scenario.Clients];
        _peers = wrapper ? [] : new Socket[scenario.Clients];
        using var listener = wrapper ? null : Tcp();
        IPEndPoint address;
        if (wrapper)
        {
            _server = new TcpServer(Host, 0) { NoDelay = true };
            _server.OnError += e => Volatile.Write(ref _failure, e.Exception ?? new IOException(e.Message));
            _server.Start();
            address = _server.GetLocalAddress()!;
        }
        else
        {
            listener!.Bind(Local);
            listener.Listen();
            address = (IPEndPoint)listener.LocalEndPoint!;
        }
        for (int i = 0; i < _sinks.Length; i++)
        {
            var driver = _sinks[i] = TcpDriver();
            driver.ReceiveTimeout = 5000;
            driver.Connect(address);
            if (listener != null)
            {
                var peer = _peers[i] = listener.Accept();
                peer.NoDelay = true;
                peer.SendTimeout = 5000;
            }
        }
        if (_server != null && !SpinWait.SpinUntil(() => _server.ConnectionCount == _sinks.Length, Helpers.Timeout))
            throw new TimeoutException("Fan-out server did not accept all connections.");
    }

    public long Run(int ms)
    {
        long until = Deadline(ms);
        long groups = 0, now;
        do
        {
            BinaryPrimitives.WriteInt64LittleEndian(_tx, ++groups);
            long start = Stopwatch.GetTimestamp();
            if (_server == null)
            {
                foreach (var peer in _peers) Write(peer, _tx);
            }
            else if (_server.SendAll(_tx) != new SendAllResult(_sinks.Length, 0))
                throw Volatile.Read(ref _failure) ?? new IOException("Incomplete fan-out.");

            foreach (var receiver in _sinks)
            {
                Read(receiver, _rx);
                if (!_tx.AsSpan().SequenceEqual(_rx)) throw new IOException("Invalid fan-out payload.");
            }
            now = Stopwatch.GetTimestamp();
            _latency[_samples++ & (_latency.Length - 1)] = now - start;
        } while (now < until);
        if (Volatile.Read(ref _failure) is { } error) throw error;
        return groups * _sinks.Length;
    }

    public void Clear() => _samples = 0;

    public (double, double, double) Percentiles()
    {
        var ordered = _latency.Take(Math.Min(_samples, _latency.Length)).Order().ToArray();
        double Time(double p) => ordered[(int)((ordered.Length - 1) * p)] * 1e6 / Stopwatch.Frequency;
        return (Time(.50), Time(.95), Time(.99));
    }

    public void Dispose()
    {
        _server?.StopAsync().WaitAsync(Helpers.Timeout).GetAwaiter().GetResult();
        foreach (var peer in _peers) peer.Dispose();
        foreach (var sink in _sinks) sink.Dispose();
    }
}
