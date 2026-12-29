global using System.Buffers.Binary;
global using System.Diagnostics;
global using System.Net;
global using System.Net.Sockets;
global using System.Runtime.InteropServices;
global using System.Text;
global using System.Text.Json;
global using static SpscSockets.LanBench.Network;

namespace SpscSockets.LanBench;

// A single, explicitly allowed driver. Data ports are ephemeral, and only
// the address/port announced by the driver is allowed to exchange payloads.
internal static class Program
{
    public static int Main(string[] args)
    {
        string Get(string key, string fallback = "") =>
            args.FirstOrDefault(v => v.StartsWith("--" + key + "=", StringComparison.Ordinal))?.Split('=', 2)[1] ?? fallback;
        try
        {
            if (args.Contains("--server") == args.Contains("--client"))
                throw new ArgumentException("Select --server --bind=IP --peer=IP or --client --host=IP --port=N.");
            int port = int.Parse(Get("port", "0"));
            if (args.Contains("--client"))
            {
                using var socket = Tcp();
                socket.ConnectAsync(ParseIp(Get("host")), CheckedPort(port)).WaitAsync(Deadline).GetAwaiter().GetResult();
                using var wire = new Control(socket);
                Driver.Run(wire, Get("out", "artifacts/benchmarks/lan.json"));
            }
            else
            {
                var bind = ParseIp(Get("bind"));
                var allowed = ParseIp(Get("peer"));
                string[] tests = Get("cases", string.Join(",", Scenario.All)).Split(',');
                var plan = new Plan(HostInfo.Current, tests, int.Parse(Get("rounds", "6")), int.Parse(Get("ms", "1200")),
                    int.Parse(Get("warmup", "250")), int.Parse(Get("mib", "4")));
                plan.Validate();
                using var socket = WaitForDriver(bind, port, allowed);
                using var wire = new Control(socket);
                wire.WritePlan(plan);
                var data = TestData(plan);
                foreach (var trial in plan.Trials())
                {
                    using var responder = new Responder(trial, bind, allowed, data);
                    wire.WriteInt(responder.Port);
                    responder.Begin(CheckedPort(wire.ReadInt()));
                    responder.Phase(wire, warmup: true);
                    responder.Phase(wire, warmup: false);
                    Console.WriteLine($"Completed {trial.Case.Name} #{trial.Round} {trial.Engine}");
                }
                wire.Expect(End);
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static Socket WaitForDriver(IPAddress address, int port, IPAddress allowed)
    {
        using var listener = Tcp();
        listener.Bind(new IPEndPoint(address, port));
        listener.Listen(1);
        Console.WriteLine($"READY port={((IPEndPoint)listener.LocalEndPoint!).Port}, waiting up to 90s");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        while (true)
        {
            var socket = listener.AcceptAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
            if (((IPEndPoint)socket.RemoteEndPoint!).Address.Equals(allowed)) return socket;
            socket.Dispose();
        }
    }
}

internal sealed record HostInfo(string OS, string Runtime, string Architecture, int Processors)
{
    internal static HostInfo Current => new(RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription,
        RuntimeInformation.ProcessArchitecture.ToString(), Environment.ProcessorCount);
}

internal sealed record Plan(HostInfo Responder, string[] Cases, int Rounds, int DurationMs, int WarmupMs, int TransferMiB)
{
    internal int TransferBytes => TransferMiB * 1024 * 1024;
    internal void Validate()
    {
        if (Rounds is < 1 or > 12 || DurationMs is < 100 or > 10000 || WarmupMs is < 1 or > 3000 ||
            TransferMiB is < 1 or > 32 || Cases.Length == 0 || Cases.Distinct().Count() != Cases.Length ||
            Cases.Except(Scenario.All).Any()) throw new ArgumentException("Invalid or oversized LAN test plan.");
    }

    internal IEnumerable<Trial> Trials()
    {
        // Each engine appears first, second and last twice per six rounds.
        int[][] orders = [[0, 1, 2], [2, 1, 0], [1, 2, 0], [0, 2, 1], [2, 0, 1], [1, 0, 2]];
        foreach (string name in Cases)
            for (int i = 1; i <= Rounds; i++)
                foreach (int path in orders[(i - 1) % orders.Length])
                    yield return new(new Scenario(name), i, path);
    }
}

internal sealed record Trial(Scenario Case, int Round, int Path)
{
    internal string Engine => Path switch { 0 => "Socket", 1 => "ServerOnly", _ => "SpscSockets" };
    internal bool LibraryServer => Path != 0;
    internal bool LibraryClient => Path == 2;
}

internal sealed record Scenario(string Name)
{
    internal static readonly string[] All = ["tcp64", "tcp4096", "tcp-text", "udp64", "udp1200", "tcp-upload", "tcp-download"];
    internal bool Datagram => Name is "udp64" or "udp1200";
    internal bool Text => Name == "tcp-text";
    internal bool Download => Name == "tcp-download";
    internal bool Upload => Name == "tcp-upload";
    internal bool Transfer => Download || Upload;
    internal int Size => Name switch { "tcp4096" => 4096, "udp1200" => 1200, _ => Transfer ? BlockBytes : 64 };
}

internal static class Network
{
    internal const int Ready = 0x1101, Go = 0x1102, Received = 0x1103, Done = 0x1104, End = 0x1105;
    internal const int BlockBytes = 16384, WarmBytes = 256 * 1024;
    internal static readonly TimeSpan Deadline = TimeSpan.FromSeconds(45);
    internal static byte[] TestData(Plan plan)
    {
        byte[] data = new byte[WarmBytes + plan.TransferBytes];
        new Random(7891).NextBytes(data);
        return data;
    }
    internal static Socket Tcp() => new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        { NoDelay = true, SendTimeout = 30000, ReceiveTimeout = 30000 };
    internal static Socket Udp() => new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    internal static int CheckedPort(int port) => port is >= 1 and <= 65535 ? port : throw new ArgumentException("Bad port.");
    internal static IPAddress ParseIp(string value)
    {
        var ip = IPAddress.Parse(value);
        if (ip.AddressFamily != AddressFamily.InterNetwork || ip.GetAddressBytes()[0] is 0 or >= 224)
            throw new ArgumentException("Supply one explicit IPv4 unicast address.");
        return ip;
    }
    internal static void Write(Socket socket, ReadOnlySpan<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            int sent = socket.Send(bytes);
            if (sent == 0) throw new EndOfStreamException();
            bytes = bytes[sent..];
        }
    }
    internal static void Read(Socket socket, Span<byte> bytes)
    {
        while (!bytes.IsEmpty)
        {
            int received = socket.Receive(bytes);
            if (received == 0) throw new EndOfStreamException();
            bytes = bytes[received..];
        }
    }
}

// A separate low-traffic control connection exchanges only the plan, ephemeral
// ports and phase barriers. No application data or command strings are accepted.
internal sealed class Control : IDisposable
{
    private readonly NetworkStream _stream;
    internal IPAddress Local { get; }
    internal IPAddress Remote { get; }

    internal Control(Socket socket)
    {
        Local = ((IPEndPoint)socket.LocalEndPoint!).Address;
        Remote = ((IPEndPoint)socket.RemoteEndPoint!).Address;
        socket.NoDelay = true;
        _stream = new NetworkStream(socket) { ReadTimeout = 45000, WriteTimeout = 10000 };
    }

    internal int ReadInt()
    {
        Span<byte> bytes = stackalloc byte[4];
        _stream.ReadExactly(bytes);
        return BinaryPrimitives.ReadInt32BigEndian(bytes);
    }

    internal void WriteInt(int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        _stream.Write(bytes);
    }

    internal void Expect(int value)
    {
        if (ReadInt() != value) throw new InvalidDataException("Unexpected LAN phase.");
    }

    internal void WritePlan(Plan settings)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(settings);
        WriteInt(bytes.Length);
        _stream.Write(bytes);
    }

    internal Plan ReadPlan()
    {
        int size = ReadInt();
        if (size is < 1 or > 4096) throw new InvalidDataException("Invalid LAN header.");
        var bytes = new byte[size];
        _stream.ReadExactly(bytes);
        var plan = JsonSerializer.Deserialize<Plan>(bytes) ?? throw new InvalidDataException();
        plan.Validate();
        return plan;
    }
    public void Dispose() => _stream.Dispose();
}
