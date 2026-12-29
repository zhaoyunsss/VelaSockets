namespace SpscSockets.Benchmarks;

// A small window bounds kernel queue pressure. Count verified datagrams at the
// destination. A duplicate or missing sequence number fails the run. UDP can
// reorder datagrams, so compare the whole window rather than the arrival order.
internal sealed class DatagramWorkload : IWorkload
{
    private readonly Socket _sink = Udp();
    private readonly Socket? _source;
    private readonly UdpNode? _node;
    private readonly Task? _pending;
    private readonly SocketAddress _target;
    private readonly int _port, _window;
    private readonly byte[] _tx, _rx;
    private Exception? _error;
    private long _reordered;
    internal long Reordered => _reordered;

    internal DatagramWorkload(Scenario scenario, bool wrapper)
    {
        _tx = new byte[scenario.Size];
        _rx = new byte[scenario.Size];
        _window = scenario.Window;
        _sink.Bind(Local);
        _sink.ReceiveTimeout = 5000;
        _port = ((IPEndPoint)_sink.LocalEndPoint!).Port;
        _target = _sink.LocalEndPoint.Serialize();
        if (wrapper)
        {
            _node = new UdpNode(Host, 0) { SendOnly = scenario.Name == "udp-tx" };
            _node.OnError += e => Volatile.Write(ref _error, e.Exception ?? new IOException(e.Message));
            _node.Start();
        }
        else
        {
            _source = Udp();
            _source.Bind(Local);
            if (scenario.Name == "udp-duplex")
                _pending = _source.ReceiveMessageFromAsync(new byte[65508].AsMemory(), SocketFlags.None, Local).AsTask();
        }
    }

    public long Run(int ms)
    {
        long deadline = Deadline(ms);
        long count = 0;
        do
        {
            for (int i = 0; i < _window; i++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(_tx, count + i);
                if (_source != null)
                {
                    if (_source.SendTo(_tx, SocketFlags.None, _target) != _tx.Length) throw new IOException("Short send.");
                }
                else if (!_node!.Send(Host, _port, _tx)) throw new IOException("Datagram rejected.");
            }
            ulong seen = 0;
            for (int i = 0; i < _window; i++)
            {
                int received = _sink.Receive(_rx);
                long offset = BinaryPrimitives.ReadInt64LittleEndian(_rx) - count;
                if (received != _tx.Length || offset < 0 || offset >= _window || (seen & (1ul << (int)offset)) != 0)
                    throw new IOException($"UDP window {count}, index {i}, offset {offset}, size {received}.");
                seen |= 1ul << (int)offset;
                if (offset != i) _reordered++;
            }
            count += _window;
        } while (Stopwatch.GetTimestamp() < deadline);
        if (Volatile.Read(ref _error) is { } error) throw error;
        return count;
    }
    public void Clear() => _reordered = 0;
    public (double, double, double) Percentiles() => default;
    public void Dispose()
    {
        if (_reordered != 0) Console.WriteLine($"UDP delivered {_reordered} packets out of order.");
        _node?.StopAsync().WaitAsync(Helpers.Timeout).GetAwaiter().GetResult();
        _source?.Dispose();
        if (_pending != null)
        {
            try { _pending.WaitAsync(Helpers.Timeout).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }
        _sink.Dispose();
    }
}
