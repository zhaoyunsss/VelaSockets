global using System.Buffers.Binary;
global using System.Diagnostics;
global using System.Net;
global using System.Net.Sockets;
global using System.Runtime.InteropServices;
global using System.Text.Json;
global using static VelaSockets.Benchmarks.Helpers;
using System.Reflection;

namespace VelaSockets.Benchmarks;

internal enum Mode { Tcp, Framed, Stream, Push, Node, Unicast, Connected, Events, Session, UdpSend, TcpText, UdpText, FanOut, FramePush, TextPush }
internal record Scenario(string Name, Mode Mode, int Size, int Clients = 1, int Window = 1)
{
    internal bool Datagram => Mode is Mode.Node or Mode.Unicast or Mode.Connected or Mode.Session or Mode.UdpText;
    internal bool Text => Mode is Mode.TcpText or Mode.UdpText;
    internal bool Prefix => Mode is Mode.Framed or Mode.TcpText;
    internal bool Throughput => Mode is Mode.Stream or Mode.Push or Mode.Events or Mode.FramePush or Mode.TextPush;
}

internal record Sample(string Case, string Engine, int Round, long Operations, long Bytes, double Seconds,
    double CpuSeconds, long Allocated, int Gen0, int Gen1, int Gen2, double P50, double P95, double P99, long Reordered)
{
    public double Mps => Operations / Seconds / 1e6;
    public double MiBs => Bytes / Seconds / 1048576;
    public double AllocPerOp => (double)Allocated / Operations;
    public double CpuNsPerOp => 1e9 * CpuSeconds / Operations;
}

internal static class Program
{
    private static readonly Scenario[] Scenarios =
    [
        new("tcp64", Mode.Tcp, 64),
        new("tcp4096", Mode.Tcp, 4096),
        new("tcp8x64", Mode.Tcp, 64, 8),
        new("tcp-frame", Mode.Framed, 64),
        new("tcp-text", Mode.TcpText, 64),
        new("tcp-fanout", Mode.FanOut, 256, 8),
        new("tcp-burst", Mode.Tcp, 256, Window: 64),
        new("tcp-rx", Mode.Stream, 65536),
        new("tcp-tx", Mode.Push, 16384),
        new("tcp-tx64", Mode.Push, 64),
        new("tcp-events", Mode.Events, 64),
        new("tcp-frame-tx", Mode.FramePush, 64),
        new("tcp-text-tx", Mode.TextPush, 64),
        new("udp64", Mode.Node, 64),
        new("udp1200", Mode.Node, 1200),
        new("udp-text", Mode.UdpText, 64),
        new("udp-fast", Mode.Unicast, 64),
        new("udp-fixed", Mode.Connected, 64),
        new("udp-session", Mode.Session, 64),
        new("udp-duplex", Mode.UdpSend, 256, Window: 8),
        new("udp-tx", Mode.UdpSend, 256, Window: 8)
    ];

    public static int Main(string[] args)
    {
        string Option(string name, string fallback) =>
            args.FirstOrDefault(a => a.StartsWith("--" + name + "=", StringComparison.Ordinal))?.Split('=', 2)[1] ?? fallback;
        SetLoopback(Option("address", "127.0.0.1"));
        if (args.Contains("--managed"))
        {
            ManagedWorkload.Run(int.Parse(Option("rounds", "7")), int.Parse(Option("ms", "250")),
                int.Parse(Option("warmup", "400")), Option("out", "artifacts/benchmarks/managed.json"));
            return 0;
        }
        if (args.Contains("--stress"))
        {
            Stress.RunAsync(int.Parse(Option("clients", "128")), int.Parse(Option("seconds", "60")),
                int.Parse(Option("cycles", "2")), Option("out", "artifacts/benchmarks/stress.json"),
                args.Contains("--trace-start"), args.Contains("--idle-start"), int.Parse(Option("backlog", "0")),
                int.Parse(Option("accepts", "0")))
                .GetAwaiter().GetResult();
            return 0;
        }
        var cases = Option("cases", "all").Split(',');
        ReadSize = int.Parse(Option("read-size", "16384"));
        if (ReadSize is <= 0 or > 1048576) throw new ArgumentOutOfRangeException(nameof(ReadSize));
        NativeCancellation = args.Contains("--native-cancel");
        MatchSend = args.Contains("--match-send");
        bool control = args.Contains("--control");
        int ms = int.Parse(Option("ms", "1500"));
        int warm = int.Parse(Option("warmup", "600"));
        int rounds = int.Parse(Option("rounds", "5"));
        double min = double.Parse(Option("min-ratio", "0"), System.Globalization.CultureInfo.InvariantCulture);
        string file = Option("out", "artifacts/benchmarks/results.json");
        var selected = Scenarios.Where(s => cases.Contains("all") || cases.Contains(s.Name)).ToArray();
        if (selected.Length == 0 || cases.Any(c => c != "all" && !Scenarios.Any(s => s.Name == c))
            || ms < 50 || warm < 1 || rounds < 1)
            throw new ArgumentException("Use --cases=all or comma-separated names: " + string.Join(",", Scenarios.Select(s => s.Name)));

        var environment = new
        {
            Utc = DateTimeOffset.UtcNow,
            Library = LibraryVersion,
            OS = RuntimeInformation.OSDescription,
            Framework = RuntimeInformation.FrameworkDescription,
            Architecture = RuntimeInformation.ProcessArchitecture.ToString(),
            Cpus = Environment.ProcessorCount, ServerGC = System.Runtime.GCSettings.IsServerGC,
            Stopwatch.Frequency, DurationMs = ms, WarmupMs = warm, Rounds = rounds, ReadSize, NativeCancellation,
            Address = Host, Control = control, MatchSend
        };
        Console.WriteLine(JsonSerializer.Serialize(environment));
        ThreadPool.GetMinThreads(out int workers, out int io);
        ThreadPool.SetMinThreads(Math.Max(workers, 24), io);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        var samples = new List<Sample>();
        bool ok = true;
        // A and B run exactly the same native code. With six permutations
        // each implementation occupies each position twice per six rounds.
        string[] engines = ["Socket", "VelaSockets", "SocketRepeat"];
        int[][] orders = control ? [[0, 1, 2], [2, 1, 0], [1, 2, 0], [0, 2, 1], [2, 0, 1], [1, 0, 2]]
                                 : [[0, 1], [1, 0]];
        foreach (var scenario in selected)
        {
            Console.WriteLine($"\n{scenario.Name,-14}     kOps/s     MiB/s      p50      p95      p99   B/op CPU ns/op");
            for (int i = 1; i <= rounds; i++)
            {
                foreach (int index in orders[(i - 1) % orders.Length])
                {
                    Sample s = Run(scenario, engines[index], i, ms, warm);
                    samples.Add(s);
                    Console.WriteLine($"{i,2} {s.Engine,-11} {s.Mps * 1000,10:F1} {s.MiBs,9:F1} {s.P50,8:F2} {s.P95,8:F2} {s.P99,8:F2} {s.AllocPerOp,6:F1} {s.CpuNsPerOp,9:F0}");
                }
                File.WriteAllText(file, JsonSerializer.Serialize(new { environment, selected, samples },
                    new JsonSerializerOptions { WriteIndented = true }));
            }
            var rows = samples.Where(s => s.Case == scenario.Name).ToArray();
            var native = rows.Where(s => s.Engine != "VelaSockets").ToArray();
            var library = rows.Where(s => s.Engine == "VelaSockets").ToArray();
            var ratio = Median(library.Select(s => s.MiBs)) / Median(native.Select(s => s.MiBs));
            var paired = library.Select(l => l.MiBs / Median(native.Where(n => n.Round == l.Round).Select(n => n.MiBs)));
            var repeat = control ? $", raw B/A {Median(native.Where(n => n.Engine == "SocketRepeat").Select(n => n.MiBs)) / Median(native.Where(n => n.Engine == "Socket").Select(n => n.MiBs)):P1}" : "";
            Console.WriteLine($"Median {scenario.Name} {ratio:P1} of Socket, paired median {Median(paired):P1}{repeat}");
            if (ratio < min) ok = false;
        }
        return ok ? 0 : 2;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return (sorted[sorted.Length / 2] + sorted[(sorted.Length - 1) / 2]) * .5;
    }

    private static Sample Run(Scenario scenario, string engine, int round, int ms, int warm)
    {
        bool wrapper = engine == "VelaSockets";
        using IWorkload workload = scenario.Mode == Mode.UdpSend ? new DatagramWorkload(scenario, wrapper)
            : scenario.Mode == Mode.FanOut ? new FanOutWorkload(scenario, wrapper)
            : scenario.Throughput ? new StreamWorkload(scenario, wrapper) : new EchoWorkload(scenario, wrapper);
        workload.Run(warm);
        workload.Clear();
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        long allocated = GC.GetTotalAllocatedBytes(true);
        int gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2);
        var cpu = process.TotalProcessorTime;
        long started = Stopwatch.GetTimestamp();
        long ops = workload.Run(ms);
        double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
        var spent = process.TotalProcessorTime - cpu;
        long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        gen0 = GC.CollectionCount(0) - gen0;
        gen1 = GC.CollectionCount(1) - gen1;
        gen2 = GC.CollectionCount(2) - gen2;
        if (ops <= 0) throw new InvalidOperationException("No progress.");
        var (p50, p95, p99) = workload.Percentiles();
        return new(scenario.Name, engine, round, ops, ops * scenario.Size,
            seconds, spent.TotalSeconds, bytes, gen0, gen1, gen2, p50, p95, p99,
            (workload as DatagramWorkload)?.Reordered ?? 0);
    }
}

internal interface IWorkload : IDisposable
{
    long Run(int ms);
    void Clear();
    (double, double, double) Percentiles();
}

internal static class Helpers
{
    internal static readonly string LibraryVersion = typeof(SocketComponent).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    internal static int ReadSize { get; set; } = 16384;
    internal static bool MatchSend { get; set; }
    internal static bool NativeCancellation { get; set; }
    internal static IPEndPoint Local { get; private set; } = new(IPAddress.Loopback, 0);
    internal static string Host { get; private set; } = "127.0.0.1";
    internal static string? BindHost => Host == "127.0.0.2" ? Host : null;
    internal static void SetLoopback(string host)
    {
        if (host is not ("127.0.0.1" or "127.0.0.2" or "::1"))
            throw new ArgumentException("Select 127.0.0.1, 127.0.0.2 or ::1 for local benchmarks.");
        Host = host;
        Local = new(IPAddress.Parse(host), 0);
    }
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    internal static long Deadline(int ms) => Stopwatch.GetTimestamp() + Stopwatch.Frequency * ms / 1000;
    internal static Socket Tcp() => new(Local.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
    internal static Socket Udp() => new(Local.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
    internal static Socket TcpDriver()
    {
        var driver = Tcp();
        if (BindHost != null) driver.Bind(Local);
        return driver;
    }

    internal static void Write(Socket socket, ReadOnlySpan<byte> data)
    {
        while (true)
        {
            int count = socket.Send(data);
            if (count == data.Length) return;
            if (count == 0) throw new EndOfStreamException();
            data = data[count..];
        }
    }

    internal static void Read(Socket socket, Span<byte> data)
    {
        while (true)
        {
            int count = socket.Receive(data);
            if (count == data.Length) return;
            if (count == 0) throw new EndOfStreamException();
            data = data[count..];
        }
    }

    internal static (Socket driver, Socket responder) Pair()
    {
        using var listener = Tcp();
        listener.Bind(Local);
        listener.Listen();
        var driver = TcpDriver();
        driver.Connect(listener.LocalEndPoint!);
        var accepted = listener.Accept();
        accepted.NoDelay = true;
        return (driver, accepted);
    }
}
