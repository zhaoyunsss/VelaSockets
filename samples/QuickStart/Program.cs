using VelaSockets;
using System.Text;

// Run with no arguments for a self-contained demo. All traffic stays on loopback.
Console.OutputEncoding = Encoding.UTF8;
var mode = args.FirstOrDefault()?.ToLowerInvariant() ?? "all";
if (mode is "all" or "tcp") await Tcp();
if (mode is "all" or "agent") await Agent();
if (mode is "all" or "udp") await Udp();
if (mode is "all" or "multicast") await Multicast();
if (mode is not ("all" or "tcp" or "agent" or "udp" or "multicast"))
{
    Console.Error.WriteLine("选择 all、tcp、agent、udp 或 multicast");
    return 1;
}
return 0;

static async Task Tcp()
{
    await using var server = new TcpServer("127.0.0.1", 0) { Framing = TcpFraming.LengthPrefix };
    server.OnReceive += msg => msg.Reply(msg.Data);
    server.OnError += Log;
    server.Start();

    await using var client = new TcpClient("127.0.0.1", server.GetLocalAddress()!.Port)
        { Framing = TcpFraming.LengthPrefix, NoDelay = true, KeepAlive = true };
    var reply = Signal();
    client.OnReceive += msg => reply.TrySetResult(msg.Text);
    client.OnError += Log;
    await client.ConnectAsync();
    if (!client.Send("你好，TCP")) throw new IOException("发送被拒绝");
    await Check(reply.Task, "你好，TCP");
}

static async Task Agent()
{
    await using var server = new TcpServer("127.0.0.1", 0) { Framing = TcpFraming.Lines };
    server.OnReceive += msg => msg.Reply("在线");
    server.Start();
    int port = server.GetLocalAddress()!.Port;

    await using var agent = new TcpAgent { Framing = TcpFraming.Lines };
    var devices = new Dictionary<string, TaskCompletionSource<string>> { ["A"] = Signal(), ["B"] = Signal() };
    agent.OnError += Log;
    agent.OnConnect += e => agent.Send(e.ConnectionId, "查询");
    agent.OnReceive += msg => devices[(string)msg.Tag!].TrySetResult($"{msg.Tag} {msg.Text}");
    agent.Start();
    foreach (string name in devices.Keys) agent.Connect("127.0.0.1", port, tag: name);
    foreach (var (name, reply) in devices) await Check(reply.Task, $"{name} 在线");
}

static async Task Udp()
{
    await using var server = new UdpServer("127.0.0.1", 0);
    server.OnReceive += msg => msg.Reply(msg.Data);
    server.OnError += Log;
    server.Start();

    await using var client = new UdpClient("127.0.0.1", server.GetLocalAddress()!.Port);
    var reply = Signal();
    client.OnReceive += msg => reply.TrySetResult(msg.Text);
    client.OnError += Log;
    client.Connect();
    if (!client.Send("你好，UDP")) throw new IOException("发送被拒绝");
    await Check(reply.Task, "你好，UDP");
}

static async Task Multicast()
{
    const string group = "239.251.47.20";
    // TTL=0 keeps this demonstration on the local machine.
    await using var node = new UdpNode(0) { MulticastInterface = "127.0.0.1", MulticastTtl = 0 };
    var received = Signal();
    node.OnReceive += msg => received.TrySetResult($"{msg.Destination} {msg.Text}");
    node.OnError += Log;
    node.Start();
    node.JoinGroup(group);

    await using var sender = UdpCast.Multicast(group, node.GetLocalAddress()!.Port);
    sender.MulticastInterface = "127.0.0.1";
    sender.MulticastTtl = 0;
    sender.SendOnly = true;
    sender.OnError += Log;
    sender.Connect();
    if (!sender.Send("发现设备")) throw new IOException("发送被拒绝");
    await Check(received.Task, $"{group} 发现设备");
    node.LeaveGroup(group);
}

static TaskCompletionSource<string> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
static void Log(SocketFailure error) => Console.Error.WriteLine($"{error.Operation} {error.Kind} {error.Message}");
static async Task Check(Task<string> reply, string expected)
{
    string text = await reply.WaitAsync(TimeSpan.FromSeconds(5));
    if (text != expected) throw new InvalidDataException(text);
    Console.WriteLine(text);
}
