using System.Text;

namespace VelaSockets.Benchmarks;

/// <summary>Unidirectional throughput. Measurement ends when the far side has
/// received the entire byte count, not when data enters a queue.</summary>
internal sealed class StreamWorkload : IWorkload
{
    private readonly byte[] _data;
    private readonly byte[]? _expected, _binary;
    private readonly string? _text;
    private readonly TcpServer? _server;
    private readonly TcpClient? _client;
    private readonly Socket? _source, _sink;
    private readonly Task? _reader;
    private readonly CancellationTokenSource? _nativeCancellation;
    private long _received;
    private long _sent;
    private readonly bool _events;
    private Exception? _failure;

    internal StreamWorkload(Scenario scenario, bool wrapper)
    {
        _data = new byte[scenario.Size];
        _events = scenario.Mode == Mode.Events;
        _data.AsSpan().Fill(0x5A);
        if (scenario.Mode is Mode.FramePush or Mode.TextPush)
        {
            if (scenario.Mode == Mode.TextPush) _text = "012345678901中文消息中文消息中文消息中文消息";
            else
            {
                _binary = new byte[scenario.Size - 4];
                new Random(42).NextBytes(_binary);
            }
            WriteFrame();
            _expected = new byte[ReadSize + scenario.Size];
            for (int i = 0; i < _expected.Length; i++) _expected[i] = _data[i % _data.Length];
        }
        if (!wrapper)
        {
            if (NativeCancellation && scenario.Mode == Mode.Stream) _nativeCancellation = new();
            (_source, _sink) = Pair();
            _reader = ReadLoop(_sink);
        }
        else if (scenario.Mode == Mode.Stream)
        {
            _server = new TcpServer(Host, 0) { NoDelay = true, ReadBufferSize = ReadSize };
            _server.OnReceive += m => Receive(m.Data);
            _server.OnError += Fail;
            _server.Start();
            _source = TcpDriver();
            _source.Connect(_server.GetLocalAddress()!);
        }
        else
        {
            using var listener = Tcp();
            listener.Bind(Local);
            listener.Listen();
            _client = new TcpClient(Host, ((IPEndPoint)listener.LocalEndPoint!).Port) { NoDelay = true, BindAddress = BindHost };
            if (_expected != null) _client.Framing = TcpFraming.LengthPrefix;
            _client.OnError += Fail;
            if (_events) _client.OnSend += e => Interlocked.Add(ref _sent, e.Bytes);
            _client.Connect();
            _sink = listener.Accept();
            _sink.NoDelay = true;
            _reader = ReadLoop(_sink);
        }
        if (_source is not null) _source.SendTimeout = 5000;
    }

    private void WriteFrame()
    {
        if (_text != null)
        {
            int size = Encoding.UTF8.GetBytes(_text, _data.AsSpan(4));
            BinaryPrimitives.WriteInt32BigEndian(_data, size);
        }
        else
        {
            BinaryPrimitives.WriteInt32BigEndian(_data, _binary!.Length);
            _binary.CopyTo(_data.AsSpan(4));
        }
    }

    private void Fail(SocketFailure e) => Volatile.Write(ref _failure, e.Exception ?? new IOException(e.Message));
    private void Receive(ReadOnlySpan<byte> data)
    {
        // One reader. A repeated pattern covers arbitrary TCP segmentation.
        bool valid = _expected == null
            ? data[0] == 0x5A && data[^1] == 0x5A
            : data.SequenceEqual(_expected.AsSpan((int)(_received % _data.Length), data.Length));
        if (!valid) Volatile.Write(ref _failure, new IOException("Data mismatch."));
        Interlocked.Add(ref _received, data.Length);
    }

    private async Task ReadLoop(Socket socket)
    {
        var data = new byte[ReadSize];
        var token = _nativeCancellation?.Token ?? default;
        while (true)
        {
            int count = await socket.ReceiveAsync(data.AsMemory(), SocketFlags.None, token).ConfigureAwait(false);
            if (count == 0) return;
            Receive(data.AsSpan(0, count));
        }
    }

    public long Run(int ms)
    {
        long start = Interlocked.Read(ref _received);
        long until = Deadline(ms);
        long count = 0;
        do
        {
            if (_source != null)
            {
                if (_expected != null) WriteFrame();
                Write(_source, _data);
                if (_events) Interlocked.Add(ref _sent, _data.Length);
            }
            else
            {
                var limits = _client!.Limits;
                if (_client.PendingBytes > Math.Min(limits.MaxPendingBytes, limits.MaxPendingSends * _data.Length) - _data.Length)
                {
                    _client.WaitForSendIdleAsync().WaitAsync(Helpers.Timeout).GetAwaiter().GetResult();
                    continue;
                }
                bool accepted = _text != null ? _client.Send(_text) : _client.Send(_binary ?? _data);
                if (!accepted) throw Volatile.Read(ref _failure) ?? new IOException("Send failed.");
            }
            count++;
        } while (Stopwatch.GetTimestamp() < until);
        if (_client != null) _client.WaitForSendIdleAsync().WaitAsync(Helpers.Timeout).GetAwaiter().GetResult();
        long expected = start + count * _data.Length;
        if (_events && Interlocked.Read(ref _sent) != expected) throw new IOException("Send notification mismatch.");
        long limit = Deadline(5000);
        while (Interlocked.Read(ref _received) < expected && Stopwatch.GetTimestamp() < limit) Thread.Yield();
        if (Volatile.Read(ref _failure) is { } failure) throw failure;
        if (Interlocked.Read(ref _received) != expected)
            throw new IOException($"Expected {expected} bytes, got {_received}.");
        return count;
    }

    public void Clear() { }
    public (double, double, double) Percentiles() => default;

    public void Dispose()
    {
        _server?.StopAsync().WaitAsync(Helpers.Timeout).GetAwaiter().GetResult();
        _client?.StopAsync().WaitAsync(Helpers.Timeout).GetAwaiter().GetResult();
        _source?.Dispose();
        if (_reader != null)
        {
            try { _reader.WaitAsync(Helpers.Timeout).GetAwaiter().GetResult(); }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { }
        }
        _sink?.Dispose();
        _nativeCancellation?.Dispose();
    }
}
