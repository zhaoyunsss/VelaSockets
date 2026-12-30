# VelaSockets · 风帆

**简体中文** · [English](README.en.md) · [MITNC-1.0](LICENSE)

用 C# 原生 `System.Net.Sockets` 写的 TCP / UDP 通信库。用 `OnReceive` 订阅消息，用 `msg.Reply(...)` 原路回复。支持单播、广播、多播、TCP 分帧、系统保活和端口复用。

面向 .NET 8 和 .NET 10，采用 HP-Socket 风格的组件和事件，发送队列使用 [SpscBuffers](https://github.com/zhaoyunsss/SpscBuffers)。NuGet 包名和 C# 命名空间均为 `VelaSockets`。

[入门程序](samples/QuickStart/Program.cs) · [两机互通](samples/TwoMachines/Program.cs) · [安装与双机验收](benchmarks/INTEROP.md) · [完整功能与默认值](DESIGN.md) · [应用层与原生对照](benchmarks/RESULTS.md) · [Wi-Fi 互通记录](benchmarks/WIFI.md) · [跨平台问题清单](SOCKET-ISSUES.md)

## 先跑一次

仓库使用 .NET 10 或更新版本的 SDK。新项目建议选 .NET 10，保留 `net8.0` 目标供旧项目兼容使用。[微软已结束 .NET 8 支持](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)。如果已经在仓库根目录，只需运行最后一行。程序自动选取空闲回环端口，启动两端，核对回复后退出。

```sh
git clone https://github.com/zhaoyunsss/VelaSockets.git
cd VelaSockets
dotnet run --project samples/QuickStart -c Release -f net10.0
```

在命令末尾加 `-- tcp`、`-- agent`、`-- udp` 或 `-- multicast` 可以只跑一个示例。多播示例只在本机回环接口传输，运行环境需要允许该接口收发多播。编译 .NET 8 示例时将参数改成 `-f net8.0`。

### 在两台机器上互通

把命令中的地址换成各自的网卡地址。两端都按“本机 IP、对端 IP、端口”的顺序填写。先在第一台机器启动服务，再在第二台机器连接。请在可信网络使用，确认该端口允许 TCP 和 UDP 通信。

```sh
dotnet run --project samples/TwoMachines -c Release -f net10.0 -- listen 192.168.1.20 192.168.1.21 9000
dotnet run --project samples/TwoMachines -c Release -f net10.0 -- connect 192.168.1.21 192.168.1.20 9000
```

第一条命令也可省略末尾的端口，让系统分配，再用终端显示的端口连接。程序先用 UDP 收发 GBK 文本，再用 `TcpAgent` 建立 8 条连接。服务端发送欢迎语，客户端回复设备名并连续群发 128 条 UTF-8 消息。每个接收端核对顺序和内容，包含换行和大于读缓冲区的消息。两端回读 TCP 保活参数，验证结束后自行退出。该示例要求系统能设置并回读三个保活参数，只凭 IP 限制来源不能代替身份认证。

## 最小 TCP 回显服务

```csharp
using VelaSockets;

using var server = new TcpServer(9000);
server.OnReceive += msg => msg.Reply(msg.Data);
server.Start();
Console.ReadLine();
```

只填端口会监听全部 IPv4 网卡。只在本机使用时写 `new TcpServer("127.0.0.1", 9000)`。地址或端口冲突时，`Start()` 直接抛出原始 `SocketException`。需要系统分配端口时传入 `0`，再读 `server.GetLocalAddress()!.Port`。

**默认 TCP 传输原始字节流。** 一次发送可能触发多次接收，几次发送也可能合在一次接收中。原始回显用 `msg.Data` 最方便。自己设计消息协议时，建议在两端都设置 `Framing = TcpFraming.LengthPrefix`，然后再用 `msg.Text` 读取完整文本。对接已有协议的设备，选择符合其约定的分帧方式。

| 两端约定 | 设置 | 接收事件看到的内容 |
| --- | --- | --- |
| 连续字节流 | `TcpFraming.Raw` | 本次读取的有效字节 |
| 一行一条命令 | `TcpFraming.Lines` | 去掉 LF 或 CRLF 的单行正文。发送时自动追加 LF |
| 每条固定长度 | `TcpFraming.FixedSize(128)` | 恰好 128 字节 |
| 长度加正文 | `TcpFraming.LengthPrefix` | 四字节大端无符号长度之后的正文。长度按字节计 |

## 选一个组件

| 需求 | 组件 | 启动 | 发送 |
| --- | --- | --- | --- |
| 接受 TCP 连接 | `TcpServer` | `Start()` | `Send(id, data)`、`SendAll(data)` |
| 主动连接一台设备 | `TcpClient` | `Connect()` 或 `await ConnectAsync()` | `Send(data)` |
| 主动管理多台 TCP 设备 | `TcpAgent` | `Start()` 后多次 `Connect(host, port)` | `Send(id, data)`、`SendAll(data)` |
| 一个端口同时收发单播、广播和多播 | `UdpNode` | `Start()` | `Send(ip, port, data)`、`Broadcast`、`Multicast` |
| 按来源端点管理 UDP 会话 | `UdpServer` | `Start()` | `Send(id, data)`、`SendAll(data)` |
| 固定 UDP 目标 | `UdpClient` | `Connect()` | `Send(data)` |
| 固定多播组或广播地址 | `UdpCast` | `Connect()` | `Send(data)` |

同一文件也使用 `System.Net.Sockets` 时，可用 `new VelaSockets.TcpClient(...)` 或 `new VelaSockets.UdpClient(...)` 消除同名类型歧义。

### UDP 单播、广播与多播

下面的局域网示例会实际发送数据。先把示例中的目标 IP、端口和组地址换成自己的设备参数。

```csharp
using VelaSockets;

await using var node = new UdpNode(9000);
node.OnReceive += msg => Console.WriteLine($"{msg.Remote} → {msg.Destination}  {msg.Text}");
node.OnReceiveFailed += e => Console.Error.WriteLine(e.Message);
node.Start();
node.JoinGroup("239.10.20.30");
node.Send("192.168.1.20", 9000, "查询");
node.Broadcast(9000, "发现");
node.Multicast("239.10.20.30", 9000, "上线");
Console.ReadLine();
node.LeaveGroup("239.10.20.30");
```

- 多播只发送时无需入组。`UdpCast.Multicast(group, port)` 默认收发并自动入组。IPv4 选网卡用 `MulticastInterface`，IPv6 用 `MulticastInterfaceIndex`。
- `UdpNode`、`UdpClient`、`UdpCast` 可在启动前设置 `SendOnly = true`，跳过接收循环。纯单播节点可用 `ReceivePacketInformation = false`，此时无法入组，也没有 `Destination` 和接口号。
- UDP 每次交付整个数据报。零字节包合法。超限包整包拒绝，下一包还能继续收。网络或内核直接丢弃的包可能没有任何通知。

### 主动连接多台设备

```csharp
using VelaSockets;

await using var agent = new TcpAgent { Framing = TcpFraming.Lines, KeepAlive = true };
agent.OnConnect += e => agent.Send(e.ConnectionId, "查询");
agent.OnReceive += m => Console.WriteLine($"{m.Tag} {m.Text}");
agent.OnClose += e => Console.WriteLine($"{e.ConnectionId} {e.Reason}");
agent.OnError += e => Console.Error.WriteLine($"{e.Operation} {e.Kind} {e.Message}");
agent.Start();
long first = agent.Connect("192.168.1.20", 9000, tag: "设备 A");
agent.Connect("192.168.1.21", 9000, out var second, tag: "设备 B");
Console.ReadLine();
```

`Connect` 返回 ID 表示 Agent 已受理请求。收到 `OnConnect` 才能主动发送。建连失败通过 `OnError` 给出连接 ID、`Host`、`TargetPort` 和 `Tag`。同一个目标重连会获得新 ID。两种 Server 都先触发 `OnAccept` 供应用调用 `e.Reject()`，通过后才触发 `OnConnect`。欢迎消息放在 `OnConnect` 发送。

## 回复、事件与失败

```csharp
// 以下三种回复任选一种
msg.Reply(msg.Data);              // 原样回传二进制正文
msg.Reply("收到");               // 默认 UTF-8
msg.Reply("收到", gbk);          // 仅这一次用指定编码
```

`gbk` 可在应用启动时执行 `Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)` 后用 `Encoding.GetEncoding(936)` 获得。读取用 `msg.GetText(gbk)`。即使接收自多播组，`Reply` 也只回复发送人。TCP 回复会自动补上约定的帧头或行尾。

**接收回调是同步的。** `msg.Data` 是只读的借用字节，回调返回后缓冲区即可复用。要跨线程、跨 `await` 或长期保存时，先复制 `msg.Data.ToArray()` 和需要的字段。不同连接能并发处理。设置 `msg.Handled = true` 可阻止当前消息继续分发。不要在回调内阻塞等待本次连接退出。

`msg.Remote` 和 `GetLocalAddress()` 等返回独立的地址快照。修改快照不会改变会话、排队中的发送目标或下一位订阅者看到的地址。同一条消息需要多次使用地址或文本时，把它们读到局部变量中。直接 `msg.Reply(msg.Data)` 可以省去复制地址和解码字符串的开销。

| 发生的事 | 应用看到的结果 |
| --- | --- |
| 启动失败、端口占用、参数错误 | 调用处抛异常。系统错误保留 `SocketErrorCode` 和 `NativeErrorCode` |
| `Send` / `Reply` 返回 `false` | 本次没有被受理。运行中可用 `OnError` 区分队列满、目标已失效或超限 |
| `Send` / `Reply` 返回 `true` | 触发一次 `OnSend` 或 `OnSendFailed`，可能在调用返回前发生。成功表示本机提交完成，业务处理结果要靠对端回执 |
| 接收失败 | `OnReceiveFailed` 和汇总事件 `OnError`。用 `WillContinue` 判断是否继续 |
| 回调抛异常 | `OnError` 指出出错的事件，其他订阅者继续处理 |
| 连接结束、组件结束 | 每条已建立连接一次 `OnClose`，整轮最后一次 `OnShutdown` |

`Stop()` 和 `Dispose()` 请求停止。等待端口释放、所有回调结束或准备重启时，在回调外使用 `await StopAsync()` 或 `await using`。`WaitAsync()` 只等待停止。`WaitForSendIdleAsync()` 等本地队列清空，发送失败仍由事件报告。等待期间仍有新消息提交时，等待也会延长。

## 调优

常用项直接设置在组件上，额外参数归入 `Limits`、`Timeouts`、`SocketOptions`。请在启动前设置。运行中可查询实际参数、入退组、暂停 TCP 接收和管理连接。完整说明见[配置速查](DESIGN.md#options)。

```csharp
server.NoDelay = true;
server.KeepAlive = true;
server.KeepAliveTime = TimeSpan.FromSeconds(30);
server.KeepAliveInterval = TimeSpan.FromSeconds(5);
server.KeepAliveRetryCount = 3;
server.SocketOptions.AcceptConcurrency = 16;
server.Limits.MaxConnections = 500;
server.Limits.MaxPendingBytes = 4 * 1024 * 1024;
server.Limits.MaxTotalPendingBytes = 64 * 1024 * 1024;
server.Timeouts.ReceiveIdle = TimeSpan.FromMinutes(10);
```

- 保活默认关闭。只开开关就使用操作系统的探测参数。保活可以发现部分失联，不能保证业务程序在响应，断线也没有严格的 45 秒期限。只有需要回收业务静默连接时才设置 `ReceiveIdle`。
- `TcpServer` 默认同时等待 16 个接入请求。不同连接的 `OnAccept`、`OnConnect` 可以并发。只想串行审核时把 `SocketOptions.AcceptConcurrency` 设成 `1`。等待审核的连接也占用连接限额。
- 每个发送队列同时受字节数和 `MaxPendingSends` 限制。已受理但暂时发不完的数据会保存在库拥有的缓冲区。多个线程可同时发送。同一连接按受理顺序提交，不会把两条消息交叉写入。
- 默认不主动共享端口。需要共享地址时显式设置 `ReuseAddressPolicy = ReuseAddressPolicy.ReuseAddress`。Linux 的 `ReusePort` 用来分摊同一端口的流量，带有平台标注。对该属性的调用用 `OperatingSystem.IsLinux()` 保护。在项目中把 CA1416 设为错误可在编译时拦截未保护的调用。
- 所有跨平台选项都以实际运行环境为准。Windows、Ubuntu 实体机和 Ubuntu WSL2 已做本机测试。Windows 与 Ubuntu 之间已验证 TCP 及 UDP 单播。macOS、跨网卡的广播和多播，以及断电失联仍需专项测试。

## 引用与验证

**从 preview.3 或更早版本升级**时，请移除旧的 `SpscSockets` 包或项目引用，改用下面的 `VelaSockets` 引用。把代码中的 `using SpscSockets;` 改为 `using VelaSockets;`，同步更新完整类型名并重新编译。七个组件的类名、方法和事件保持不变。

仓库内可直接引用 `src/VelaSockets/VelaSockets.csproj`。项目在 [third_party/SpscBuffers](third_party/SpscBuffers/README.md) 保留了原始 SpscBuffers 0.1.0 包和许可，NuGet 配置把这个包指向本地源。跨仓库引用时请将该目录添加到使用方的 NuGet 源，或把生成的两个包放在同一个本地源中。

在仓库根目录执行 `pwsh -File Pack.ps1` 会把两个 NuGet 包、各自的许可和 SHA-256 校验文件放入 `artifacts/packages`，并生成可离线转移的 ZIP。解压后可在自己的项目目录执行下面的命令，把路径换成解压目录。要让后续环境也能还原，请在使用方的 NuGet.Config 保留该本地源。

```sh
dotnet add package VelaSockets --version 0.1.0-preview.4 --source "C:\packages\VelaSockets"
```

打包后运行 `pwsh -File tests/VerifyPackage.ps1` 可使用空缓存安装并运行入门示例。默认验证 .NET 10。机器也装有 .NET 8 目标包和运行时的情况下，可再加 `-Framework net8.0`。该检查使用本地 ZIP，并验证未受平台保护的 `ReusePort` 调用触发 CA1416。

源码构建、测试和原生 Socket 对照可分别运行下面的命令。

```sh
dotnet build -c Release
dotnet test tests/VelaSockets.Tests -c Release -f net10.0
dotnet run --project benchmarks/VelaSockets.Benchmarks -c Release -f net10.0 -- --managed
dotnet run --project benchmarks/VelaSockets.Benchmarks -c Release -f net10.0 -- --control --match-send --rounds=6
```

第一项性能测试只计应用层操作时间和分配。第二项在同机用相同的客户端驱动库和两份原生实现，交替测量吞吐、CPU、延迟与分配量。详情见[测试方法](benchmarks/README.md)。跨机器 Wi-Fi 往返主要用来判断互通性。

当前版本为预览版。未内置业务心跳、自动重连、可靠 UDP、TLS 或 HP Pack 线协议兼容层。

## 许可

VelaSockets 使用 [MIT + NO CLAUDE License (MITNC-1.0)](LICENSE)。随仓库提供的 SpscBuffers 0.1.0 保留[原始许可](third_party/SpscBuffers/LICENSE)。
