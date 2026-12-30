using System.Text;
using SpscBuffers;
using VelaSockets.Internal;

namespace VelaSockets.Benchmarks;

// No Bind, Connect, Send or Receive. Only the production dispatcher, parser,
// encoder and the underlying ring are timed. One timed batch is 256 messages.
internal sealed class ManagedWorkload : IDisposable
{
    private const int Batch = 256, WireSize = 64;
    private const string Text = "012345678901中文消息中文消息中文消息中文消息";
    private readonly TcpAgent _agent = new() { Framing = TcpFraming.LengthPrefix };
    private readonly Socket _unused = Tcp();
    private readonly Peer _peer;
    private readonly byte[] _body = Encoding.UTF8.GetBytes(Text);
    private readonly byte[] _wire = new byte[Batch * WireSize];
    private readonly byte[] _destination = new byte[WireSize];
    private readonly SpscBuffer<long> _queue = new(Batch);
    private readonly FrameReader _frames, _lines, _fixed;
    private readonly byte[] _lineData = new byte[Batch * WireSize];
    private long _checksum;
    private object? _lastValue;

    private sealed record Case(string Name, Action Work, long SumPerBatch, ReceiveHandler? Second = null);
    private sealed record Timing(string Name, int Round, long Messages, double Seconds, long Allocated)
    {
        public double NsPerMessage => Seconds * 1e9 / Messages;
        public double BytesPerMessage => (double)Allocated / Messages;
    }

    private ManagedWorkload()
    {
        _agent.OnReceive += m => _checksum += m.Data.Length + m.Data[0];
        _agent.OnSend += e => _checksum += e.Bytes;
        _agent.Start();
        // A Peer provides the same message context as a connected peer.
        // Supply a local endpoint so its constructor never queries the socket.
        _peer = new Peer(_agent.Current!, _unused, 1, Local, local: Local);
        _frames = new FrameReader(_agent);
        using var lineOptions = new TcpClient { Framing = TcpFraming.Lines };
        using var fixedOptions = new TcpClient { Framing = TcpFraming.FixedSize(WireSize) };
        _lines = new FrameReader(lineOptions);
        _fixed = new FrameReader(fixedOptions);
        for (int i = 0; i < Batch; i++)
        {
            new Payload(_body).Write(_wire.AsSpan(i * WireSize, WireSize), FrameMode.LengthPrefix);
            _lineData.AsSpan(i * WireSize, WireSize - 1).Fill((byte)'x');
            _lineData[(i + 1) * WireSize - 1] = (byte)'\n';
        }
    }

    private Case[] Cases() =>
    [
        new("receive-1", Receive, Batch * (60 + '0')),
        new("receive-id", Receive, Batch * (60 + '0' + 1), m => _checksum += m.ConnectionId),
        new("receive-remote", Receive, Batch * (60 + '0' + (int)Local.AddressFamily), m =>
        {
            var remote = m.Remote;
            _lastValue = remote;
            _checksum += (int)remote.AddressFamily;
        }),
        new("receive-text", Receive, Batch * (60 + '0' + Text.Length + Text[^1]), m =>
        {
            var text = m.Text;
            _lastValue = text;
            _checksum += text.Length + text[^1];
        }),
        new("send-event", Sent, Batch * 60),
        new("prefix-merged", () => Parse(_frames, _wire, _wire.Length), Batch * (60 + '0')),
        new("prefix-split", () => Parse(_frames, _wire, 23), Batch * (60 + '0')),
        new("lines-merged", () => Parse(_lines, _lineData, _lineData.Length), Batch * (63 + 'x')),
        new("fixed-merged", () => Parse(_fixed, _wire, _wire.Length), Batch * WireSize),
        new("binary-prefix", () => Encode(false), Batch * (60 + '0')),
        new("utf8-prefix", () => Encode(true), Batch * (60 + '0')),
        new("spsc-pair", Ring, Batch * (Batch - 1) / 2)
    ];

    private void Receive()
    {
        for (int i = 0; i < Batch; i++) _agent.Deliver(_peer, _body, Local);
    }

    private void Sent()
    {
        for (int i = 0; i < Batch; i++) _agent.Sent(_peer, i + 1, _body.Length, Local);
    }

    private void Parse(FrameReader reader, ReadOnlySpan<byte> stream, int chunk)
    {
        while (!stream.IsEmpty)
        {
            var dest = reader.Writable().Span;
            int count = Math.Min(chunk, Math.Min(dest.Length, stream.Length));
            stream[..count].CopyTo(dest);
            stream = stream[count..];
            reader.Advance(count);
            while (reader.TryRead(out var body)) _agent.Deliver(_peer, body.Span, Local);
        }
        if (reader.HasBytes) throw new InvalidDataException("Unexpected tail.");
    }

    private void Encode(bool text)
    {
        for (int i = 0; i < Batch; i++)
        {
            var p = text ? new Payload(Text, null) : new Payload(_body);
            p.Write(_destination.AsSpan(0, 4 + p.Length), FrameMode.LengthPrefix);
            _checksum += _destination[3] + _destination[4];
        }
    }

    private void Ring()
    {
        for (int i = 0; i < Batch; i++)
            if (!_queue.TryWrite(i)) throw new InvalidOperationException("Queue full.");
        for (int i = 0; i < Batch; i++)
        {
            if (!_queue.TryRead(out long n) || n != i) throw new InvalidDataException("Bad FIFO sequence.");
            _checksum += n;
        }
    }

    private Timing Measure(Case item, int round, int ms)
    {
        if (item.Second != null) _agent.OnReceive += item.Second;
        long iterations = 0;
        _checksum = 0;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        long until = start + Stopwatch.Frequency * ms / 1000;
        do
        {
            item.Work();
            iterations++;
        } while (Stopwatch.GetTimestamp() < until);
        var elapsed = Stopwatch.GetElapsedTime(start);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        if (item.Second != null) _agent.OnReceive -= item.Second;
        GC.KeepAlive(_lastValue);
        if (_checksum != item.SumPerBatch * iterations) throw new InvalidDataException(item.Name);
        return new(item.Name, round, iterations * Batch, elapsed.TotalSeconds, allocated);
    }

    internal static void Run(int rounds, int ms, int warmup, string path)
    {
        if (rounds < 1 || ms < 20 || warmup < 1) throw new ArgumentOutOfRangeException(nameof(rounds));
        using var work = new ManagedWorkload();
        var cases = work.Cases();
        var samples = new List<Timing>();
        var environment = new
        {
            OS = RuntimeInformation.OSDescription, Framework = RuntimeInformation.FrameworkDescription,
            Utc = DateTimeOffset.UtcNow, Rounds = rounds, WarmupMs = warmup, DurationMs = ms, Batch,
            Address = Host, Library = LibraryVersion
        };
        foreach (var item in cases) work.Measure(item, 0, warmup);
        for (int round = 1; round <= rounds; round++)
        {
            foreach (var item in (round % 2 == 1 ? cases : cases.Reverse()))
            {
                var sample = work.Measure(item, round, ms);
                samples.Add(sample);
                Console.WriteLine($"{item.Name,-16} {round,2} {sample.NsPerMessage,7:F2} ns/msg {sample.BytesPerMessage:F3} B/msg");
            }
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(new { environment, samples }, new JsonSerializerOptions { WriteIndented = true }));
    }

    public void Dispose()
    {
        _fixed.Dispose();
        _lines.Dispose();
        _frames.Dispose();
        _unused.Dispose();
        _agent.Dispose();
    }
}
