using System.Net;
using System.Text;
using VelaSockets;

// 两台机器各运行一次。只使用指定的网卡地址和对端，测试通过后自动退出。
const int Devices = 8, Messages = 128;
const string Welcome = "欢迎连接";
Console.OutputEncoding = Encoding.UTF8;
if (args is not (["listen", _, _] or ["listen" or "connect", _, _, _]))
{
    Console.Error.WriteLine("listen 本机IPv4 对端IPv4 [端口]  或  connect 本机IPv4 对端IPv4 端口");
    return 2;
}

Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var gbk = Encoding.GetEncoding(936);
var failed = Signal();
var large = "最后一帧，跨多个接收缓冲区\n" + new string('测', 24 * 1024);
try
{
    var local = Unicast(args[1]);
    var peer = Unicast(args[2]);
    if (local.Equals(peer)) throw new ArgumentException("请使用两台机器的不同地址。");
    int port = args.Length == 4 ? int.Parse(args[3]) : 0;
    if (args[0] == "listen") await Listen(local.ToString(), peer, port);
    else await Connect(local.ToString(), new IPEndPoint(peer, port));
    return 0;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

async Task Listen(string local, IPAddress peer, int port)
{
    int closed = 0, echoed = 0;
    var done = Signal();
    await using var tcp = new TcpServer(local, port);
    Configure(tcp);
    tcp.OnAccept += e => { if (!peer.Equals(e.Remote.Address)) e.Reject(); };
    tcp.OnConnect += e =>
    {
        CheckKeepAlive(tcp, e.ConnectionId);
        Require(tcp.Send(e.ConnectionId, Welcome));
    };
    tcp.OnReceive += m =>
    {
        Require(m.Reply(m.Data));
        Interlocked.Increment(ref echoed);
    };
    tcp.OnClose += e => { if (Interlocked.Increment(ref closed) == Devices) done.TrySetResult(); };
    tcp.Start();

    // TCP 与 UDP 可以使用同一个端口号。端口被占用时 Start() 直接抛异常。
    int actual = tcp.GetLocalAddress()!.Port;
    await using var udp = new UdpServer(local, actual);
    udp.OnAccept += e => { if (!peer.Equals(e.Remote.Address)) e.Reject(); };
    udp.OnError += Error;
    udp.OnReceive += m =>
    {
        if (m.GetText(gbk) == "查询设备") Require(m.Reply("设备在线", gbk));
    };
    udp.Start();
    Console.WriteLine($"READY port={actual}  TCP + UDP");
    await Wait(done, 90);
    Require(echoed == Devices * (Messages + 1));
    Console.WriteLine($"已回显 {echoed} 帧，{closed} 条连接全部关闭，TCP 保活参数已核对。");
}

async Task Connect(string local, IPEndPoint peer)
{
    var online = Signal();
    await using var node = new UdpNode(local, 0);
    node.OnError += Error;
    node.OnReceive += m =>
    {
        if (peer.Equals(m.Remote) && m.GetText(gbk) == "设备在线") online.TrySetResult();
    };
    node.Start();
    Require(node.Send(peer, "查询设备", gbk));
    await Wait(online);
    Console.WriteLine("UDP 单播收到 GBK 回复「设备在线」。");

    // Tag 将每条连接和自己的设备、接收进度关联起来。
    int ready = 0, finished = 0;
    var registered = Signal();
    var done = Signal();
    await using var agent = new TcpAgent();
    Configure(agent);
    agent.OnConnect += e => CheckKeepAlive(agent, e.ConnectionId);
    agent.OnReceive += m =>
    {
        var device = (Device)m.Tag!;
        int step = device.Step++;
        if (step == 0) Require(m.Text == Welcome && m.Reply(device.Name));
        else if (step == 1)
        {
            Require(m.Text == device.Name);
            if (Interlocked.Increment(ref ready) == Devices) registered.TrySetResult();
        }
        else
        {
            int index = step - 1;
            Require(index <= Messages && m.Text == Frame(index));
            if (index == Messages && Interlocked.Increment(ref finished) == Devices) done.TrySetResult();
        }
    };
    agent.Start();
    for (int i = 1; i <= Devices; i++)
        agent.Connect(peer.Address.ToString(), peer.Port, tag: new Device($"设备 {i}"), bindAddress: local);
    await Wait(registered);

    for (int i = 1; i <= Messages; i++)
        Require(agent.SendAll(Frame(i)) == new SendAllResult(Devices, 0));
    await Wait(done);
    Console.WriteLine($"TCP 保活参数已核对，{Devices} 条连接互相问候，按序核对了 {Devices * Messages} 条 UTF-8 群发回显。");
}

string Frame(int index) => index == Messages ? large : $"第 {index} 条\n你好，世界！";

void Configure(TcpMultiComponent tcp)
{
    tcp.Framing = TcpFraming.LengthPrefix;
    tcp.NoDelay = true;
    tcp.KeepAlive = true;
    tcp.KeepAliveTime = TimeSpan.FromSeconds(30);
    tcp.KeepAliveInterval = TimeSpan.FromSeconds(5);
    tcp.KeepAliveRetryCount = 3;
    tcp.OnError += Error;
}

static void CheckKeepAlive(TcpMultiComponent tcp, long id)
{
    var options = tcp.GetSocketOptions(id);
    if (options is not { KeepAlive: true, KeepAliveRetryCount: 3 } ||
        options.Value.KeepAliveTime != tcp.KeepAliveTime || options.Value.KeepAliveInterval != tcp.KeepAliveInterval)
        throw new IOException("系统没有返回预期的保活参数。");
}

static IPAddress Unicast(string value)
{
    var ip = IPAddress.Parse(value);
    if (ip.GetAddressBytes() is not [> 0 and < 224, _, _, _] || IPAddress.IsLoopback(ip))
        throw new ArgumentException("需要网卡的 IPv4 单播地址。");
    return ip;
}

static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
static void Require(bool ok)
{
    if (!ok) throw new InvalidDataException("消息、顺序或受理数量不符合预期。");
}
void Error(SocketFailure error) =>
    failed.TrySetException(new IOException($"{error.Operation} {error.Kind} {error.Message}", error.Exception));
async Task Wait(TaskCompletionSource signal, int seconds = 15)
{
    await Task.WhenAny(signal.Task, failed.Task).WaitAsync(TimeSpan.FromSeconds(seconds));
    if (failed.Task.IsCompleted) await failed.Task;
}

sealed class Device(string name)
{
    public string Name { get; } = name;
    public int Step;
}
