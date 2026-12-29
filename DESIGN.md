# VelaSockets · 首版功能设计

**目标是让第一次接触 Socket 的人，也能独立完成收消息、回消息和看懂错误。** 首版确定四个 UDP 组件和三个 TCP 组件，包含 `TcpAgent`。保留 HP-Socket 风格的事件订阅。预览版已实现这七个组件。见[快速开始](README.md)、[入门示例](samples/QuickStart/Program.cs)、[双机示例](samples/TwoMachines/Program.cs)与[性能测试](benchmarks/README.md)。

[第一次收发](#first) · [回复与编码](#encoding) · [七个组件](#roles) · [配置速查](#options) · [单播、广播与多播](#udp) · [事件和错误](#events) · [端口占用与异常](#errors) · [TCP 与多设备](#tcp) · [粘包与分帧](#framing) · [TCP 保活](#keepalive) · [跨平台与复用](#platform) · [与成熟库对照](#compare) · [开源问题与验收清单](SOCKET-ISSUES.md)

<a id="first"></a>

## 1. 第一次收发

### 在自己的电脑上发出第一条消息

先运行接收端，再运行发送端。两段示例分别放在两个控制台程序里，使用同一台电脑，无需填写网卡地址。

**接收端**监听本机 9000 端口，直接把收到的字节发回原地址。它不需要知道内容是中文、图片还是设备数据。

```csharp
using var udp = new UdpNode("127.0.0.1", 9000);
udp.OnReceive += msg => msg.Reply(msg.Data);
udp.OnError += error => Console.WriteLine(error.Message);

udp.Start();
Console.ReadLine();
```

**发送端**向 9000 端口发一句话。看到“你好”就说明请求和回复都走通了。

```csharp
using var client = new UdpClient("127.0.0.1", 9000);
client.OnReceive += msg => Console.WriteLine(msg.Text);
client.OnError += error => Console.WriteLine(error.Message);

client.Connect();
if (client.Send("你好")) Console.ReadLine();
```

两个程序各用一次回车退出。只有接收端回复，发送端只打印，避免双方互相回显。换成两台电脑时，接收端改为 `new UdpNode(9000)`，发送端填接收端的局域网 IP。示例让启动异常直接暴露。需要提示用户或重试时，见[端口占用示例](#errors)。

### 学一次就能在七个组件里复用

| 想做什么 | 写法 |
| --- | --- |
| 看收到的内容 | 文本用 `msg.Text`，二进制用 `msg.Data` |
| 看谁发来的 | `msg.Remote`。需要区分不同多播组时再看 `msg.Destination` 和 `msg.InterfaceIndex` |
| 只回给发送人 | 原样回传用 `msg.Reply(msg.Data)`，回复一句话用 `msg.Reply("收到")`。即使消息来自多播组，回复也只发给来源 |
| 给固定目标发消息 | `client.Send("你好")` 或 `client.Send(bytes)` |
| 看哪里出错 | 启动失败用 `try/catch`，运行中的通信故障订阅 `OnError` |
| 结束通信 | `Stop()` 或退出 `using` 作用域 |

普通回调无需返回 `HandleResult.Ok`。简单用法只传地址、端口，原来的无参构造及 `Address`、`Port` 属性写法仍可用。

<a id="encoding"></a>

### 回复文本默认用 UTF-8，也可以单次指定编码

`Reply` 帮你选好回复目标。在 `UdpNode` 里，`msg.Reply(bytes)` 等价于 `udp.Send(msg.Remote, bytes)`。在 `TcpAgent` 里，它沿收到消息的那条连接发回去。

| 想发什么 | 调用方式 | 对端怎样读取正文 |
| --- | --- | --- |
| 普通文本 | `msg.Reply("收到")` | `msg.Text`，默认 UTF-8 |
| 设备要求 GBK | `msg.Reply("收到", gbk)` | `msg.GetText(gbk)`，按约定的 GBK 解码 |
| 收到的原始字节 | `msg.Reply(msg.Data)` | `msg.Data`，不做字符转换 |

文本重载的第二个参数接受 `System.Text.Encoding`。`gbk` 代表准备好的一份 GBK 编码对象，可反复使用。显式编码只影响这次回复，下一次省略参数仍用 UTF-8。库不会猜测对端编码，也不会在正文里额外添加编码标记。主动发送也沿用 `Send("你好", gbk)` 的写法。

只用 UTF-8 时无需配置。对接 GBK 设备时，可在应用启动时准备好编码对象。下面的例子使用 `System.Text`，第一行用于注册[传统代码页](https://learn.microsoft.com/en-us/dotnet/api/system.text.codepagesencodingprovider?view=net-10.0)。

```csharp
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var gbk = Encoding.GetEncoding(936);
```

TCP 采用分帧模式时，先按字节确定一条消息的边界，再按约定解读正文。发送字节也遵守所选分帧规则，只有 `Raw` 模式完全不添加帧头或行尾。

<a id="roles"></a>

## 2. 七个组件怎么选

**先看谁主动联系谁。** 已知对方地址，只和它通信，选 `UdpClient` 或 `TcpClient`。等别人发来数据，选 `UdpNode` 或 `TcpServer`。需要固定组、设备会话或多条主动连接时再用其他组件。

| 组件 | 什么时候选它 | 启动方式 | 最常用的发送方式 |
| --- | --- | --- | --- |
| `UdpNode` | 一个端口同时和任意设备、广播地址、多个组通信 | `Start()` 或 `StartWithCast(...)` | `Send(ip, port, data)`、`Broadcast`、`Multicast`、`SendCast` |
| `UdpServer` | 把不同来源的设备当作独立会话管理 | `Start()` | `Send(connId, data)` |
| `UdpClient` | 与一个固定的 UDP 对端通信 | `Connect()` | `Send(data)` |
| `UdpCast` | 专门收发一个多播组或向一个广播地址发送 | `Connect()` | `Send(data)` |
| `TcpServer` | 接受多个客户端的连接 | `Start()` | `Send(connId, data)` |
| `TcpClient` | 主动连接一个服务 | `Connect()` | `Send(data)` |
| `TcpAgent` | 用一个对象主动连接多台设备 | `Start()` 后多次 `Connect(ip, port, out connId)` | `Send(connId, data)` |

只填监听端口时默认监听本机全部 IPv4 网卡。构造对象只保存配置，启动监听或建立通信时才占用本地端口。`Start()` 和 `StartWithCast(...)` 返回 `void`，失败直接抛异常。各组件统一用 `Stop()` 停止，`HasStarted` 和 `State` 查看状态，`GetLocalAddress()` 查询实际本地地址。多连接组件可传入 `connId` 查询指定连接。

<a id="options"></a>

### 2.1 不填配置也能用

一个原样回传字节的 TCP 服务只需要下面几行。无需先创建配置对象。

```csharp
using var server = new TcpServer(9000);
server.OnReceive += msg => msg.Reply(msg.Data);
server.Start();
Console.ReadLine();
```

如果改成一行一条指令的设备服务，在同一个 `Start()` 前按需加几行即可。只设置需要的项，事件和收发方法保持不变。

```csharp
server.Framing = TcpFraming.Lines;
server.KeepAlive = true;
server.NoDelay = true;
server.Limits.MaxConnections = 500;
server.Timeouts.Frame = TimeSpan.FromSeconds(10);
```

### 2.2 配置速查

常用开关直接写在组件上。超时、容量和系统选项分别归入 `Timeouts`、`Limits`、`SocketOptions`，下表是预览版的实际默认值。共用设置中不适用于当前角色的选项会在配置时抛异常。

| 需要调整什么 | 配置入口 | 适用范围 | 不设置时的行为 |
| --- | --- | --- | --- |
| 监听地址、端口 | `Address`、`Port` | 两种 Server、UdpNode | 只填端口时监听全部 IPv4 网卡，显式填 0 由系统分配 |
| 固定源地址、源端口 | `BindAddress`、`BindPort` | 两种 Client、UdpCast，Agent 可按目标指定 | 系统选路和分配源端口。UdpCast 接收模式默认使用目标端口 |
| 消息边界和大小 | `Framing`、`MaxFrameBytes` | 三个 TCP 组件 | 原始流。启用分帧后，单条正文上限 1 MiB |
| 应用读取块大小 | `ReadBufferSize` | 三个 TCP 组件 | 16 KiB。与系统缓冲区及单帧上限独立 |
| 保活 | `KeepAlive`、`KeepAliveTime`、`KeepAliveInterval`、`KeepAliveRetryCount` | 三个 TCP 组件 | 关闭。只启用开关时沿用系统参数，[可单独调节三项](#keepalive) |
| 小消息发送 | [`NoDelay`](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.nodelay?view=net-10.0) | 三个 TCP 组件 | `false`。设为 `true` 可禁用 Nagle 算法，不改变消息边界 |
| 建立连接的总期限 | `Timeouts.Connect` | TcpClient、TcpAgent | 10 秒，覆盖主机名解析和所有候选地址 |
| 等完整帧的期限 | `Timeouts.Frame` | 已启用 TCP 分帧 | 默认关闭。开启后从一帧首字节开始计时，超时报接收失败并关闭该连接 |
| 业务空闲回收 | `Timeouts.ReceiveIdle` | 三个 TCP 组件、UdpServer 会话 | 默认关闭。开启后从建立或最后一次收到业务数据起计时，超时关闭对应连接或会话 |
| 单次发送、正常关闭等待 | `Timeouts.Send`、`Timeouts.Close` | 全部 | 发送默认不额外限时，关闭时等待已接受发送完成的期限为 5 秒 |
| 最大连接或会话数 | `Limits.MaxConnections` | 两种 Server、TcpAgent | 10,000，满额时拒绝新目标，保留已有连接 |
| 待发送数据上限 | `Limits.MaxPendingBytes`、`Limits.MaxTotalPendingBytes` | 全部 | 每个队列 4 MiB，组件合计 64 MiB。TcpServer、TcpAgent 和 UdpServer 每个连接或会话独立排队，单目标组件及 UdpNode 各用一条队列 |
| 限制积压条数 | `Limits.MaxPendingSends` | 全部 | 每条队列 1,024 项，包含正在发送的请求。`WaitForSendIdleAsync` 可在回调外等待队列清空 |
| 等待接入的连接数 | `SocketOptions.Backlog` | TcpServer | 采用系统建议值。只管等待接入的请求，与已连通的数量分开 |
| 同时等待接入的操作数 | `SocketOptions.AcceptConcurrency` | TcpServer | 16，允许 1 至 256。不同连接可同时进入审核，设为 1 可串行处理接入事件 |
| 系统收发缓冲区大小 | `SocketOptions.ReceiveBufferSize`、`SocketOptions.SendBufferSize` | 全部 | 由系统决定，单位为字节。与单条消息上限分开 |
| IPv4 / IPv6 双栈 | [`DualMode`](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.dualmode?view=net-10.0) | IPv6 通配监听的两种 Server、UdpNode | 默认关闭。显式要求双栈时必须确认平台支持 |
| 地址共享、端口分流 | `ReuseAddressPolicy`、`ReusePort` | 绑定本地端点的组件，分流限支持的平台和角色 | 默认不共享、不分流。端口占用时[直接抛异常](#errors) |
| UDP 报文上限 | `MaxDatagramSize` | 四个 UDP 组件 | 65,507 字节。超长整包拒绝，实际可达长度还受网络约束 |
| 多播出口、传播范围、本机回环 | `MulticastInterface`、`MulticastInterfaceIndex`、`MulticastTtl`、`MulticastLoopback` | UdpNode、UdpCast | 系统选出口，TTL 或 IPv6 跳数为 1，本机回环开启 |
| 只发送 | `SendOnly` | UdpNode、UdpClient、UdpCast | 默认收发。只发送时不接收、不入组 |
| 接收目的地址和接口号 | `ReceivePacketInformation` | UdpNode | 默认开启。仅需单播时可关闭，关闭后无法入组 |

**什么时候生效。** 启动或连接前设置，运行中修改启动配置会抛出 `InvalidOperationException`。停止完成后可修改再启动。订阅、入退组、暂停和恢复接收仍可在运行中操作。Agent 单次指定的本地端点只影响本次连接。

**如何确认生效。** 用 `GetSocketOptions()` 查询本地套接字，TcpServer、TcpAgent 用 `GetSocketOptions(id)` 查询具体连接。配置属性保留请求值，查询结果反映实际值，无法查询的可选项返回 `null`。显式配置无法应用时按[异常规则](#errors)报告，不能静默忽略。系统调整的缓冲区大小以实际回读为准。

**超时如何理解。** 时长统一使用 `TimeSpan`。可选超时用 `null` 表示不设额外期限。底层 [SendTimeout](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.sendtimeout?view=net-10.0) 和 [ReceiveTimeout](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.receivetimeout?view=net-10.0) 仅约束同步调用，表中的期限是本库对外约定。

- `Frame` 从一条消息的首字节开始计时。陆续收到几个字节不延长期限，收齐整条消息后结束计时。空闲等待下一条消息时不计时。
- `ReceiveIdle` 每次收到对端应用发来的数据就重新计时，包括半帧和合法的空 UDP 报文。本机发送和 TCP 保活应答都不会重置它。
- 主动暂停接收期间，以上两项都暂停计时，恢复时沿用剩余时间。两项都启用时，先到期的一项决定关闭原因，只关闭一次。
- `Send` 从请求受理计时到本机发送完成。超时触发 `OnSendFailed`。若 TCP 已部分发送或无法确定发出了多少字节，关闭该连接，避免下一条消息接在残帧后面。

<a id="udp"></a>

## 3. UDP 功能清单

### 3.1 UdpNode · 任意目标收发

| 我要做什么 | API | 行为 |
| --- | --- | --- |
| 监听本机地址和端口 | `Start()` | 支持指定本机 IP 或全部网卡，端口为 0 时自动分配，可查询实际地址 |
| 回复发送人 | `msg.Reply(data)` 或 `Send(msg.Remote, data)` | 可直接使用本次收包的来源，无需自己拆 IP 和端口 |
| 向指定设备发送 | `Send(ip, port, data)` | 共用一个节点，连续发送给不同设备 |
| 局域网广播 | `Broadcast(port, data)` | 使用 IPv4 受限广播地址。可显式传入子网广播地址，指定网络 |
| 向指定组发送 | `Multicast(group, port, data)` | 只发送时无需入组，不改变默认目标 |
| 固定目标收发 | `StartWithCast(mode, address)`、`SendCast(data)` | 默认目标端口取 `Port`。多播模式自动入组，广播模式自动开启广播。可通过 `GetCastAddress()` 查询 |
| 区分不同来源和组 | `msg.Remote`、`msg.Destination`、`msg.InterfaceIndex` | 每个完整数据报回调一次。来源 IP 相同也能区分不同目的组 |
| 限制报文大小 | `MaxDatagramSize` | 零字节包合法。超长报文整包拒收并通知失败，下一包仍可正常接收 |

### 3.2 UdpCast · 只关心一个广播地址或多播组

固定多播组只填组地址和端口。命名入口直接说明用途，不用先记传播模式枚举。

```csharp
using var group = UdpCast.Multicast("239.255.42.1", 9000);
group.OnReceive += msg => Console.WriteLine($"{msg.Remote} 发来 {msg.Text}");
group.OnError += error => Console.WriteLine(error.Message);

group.Connect();
group.Send("大家好");
Console.ReadLine();
```

固定广播目标用 `UdpCast.Broadcast(9000)`，后续操作相同。多播默认入组，接收端默认监听组的目标端口。只发送时设 `SendOnly`，本地端口默认由系统分配，也可用 `BindPort` 指定。停止时退出本组件加入的组。**`group.Send` 发给全组，`msg.Reply` 只回给发件人。**

`UdpNode` 的收发共用绑定的本地端口。回复目标取实际收到的来源 IP 和端口，不能假定对方也在监听 9000。经过地址转换时，远端观察到的源端口可能改变。

需要在同一端口切换目标时，使用 `UdpNode`。下面是另一个独立示例，先停掉第一节的接收端，避免重复占用 9000 端口。

```csharp
using var node = new UdpNode(9000);
node.OnReceive += msg => Console.WriteLine($"{msg.Remote} 发来 {msg.Text}");
node.OnError += error => Console.WriteLine(error.Message);

node.Start();

node.Send("192.168.1.20", 9000, "查询状态");       // 一台设备
node.Broadcast(9000, "查找设备");                 // 局域网广播
node.JoinGroup("239.255.42.1");                   // 开始接收这个组
node.Multicast("239.255.42.1", 9000, "开始采集"); // 发给这个组
Console.ReadLine();
node.LeaveGroup("239.255.42.1");                  // 停止接收这个组
```

只需发送多播时可以省略入组和退组。`Broadcast` 本身就是明确的广播请求，无需另找一个启用开关。

### 3.3 UdpNode 与 UdpCast 的多播行为

- **一端口多组**。`UdpNode` 启动后可用 `JoinGroup(group)`、`LeaveGroup(group)` 加入或退出指定组。可选的第二个参数 `nic` 指定网卡。其他组和单播继续工作。
- **多网卡**。同一个组可以在不同网卡上分别加入。允许指定发送网卡，接收网卡和发送网卡可以不同。IPv4 可以用本机 IP 选网卡，IPv6 可以用接口索引。
- **固定组和临时目标共存**。`UdpNode` 的 `SendCast` 始终使用默认目标。临时向另一个组、单播地址或广播地址发送后，默认目标不变。
- **控制传播范围**。提供 `MulticastTtl`、IPv6 跳数限制、`MulticastLoopback`。可查询当前加入的组和对应网卡。
- **收发状态可见**。运行中调用 `JoinGroup`、`LeaveGroup` 失败时直接抛异常，保留组地址、网卡、操作及原因。成员列表只反映成功的变更，其他组继续工作。启动时要求加入的默认组失败，则整次启动失败。

### 3.4 UdpServer 与 UdpClient · 面向设备的通信

| 功能 | `UdpServer` | `UdpClient` |
| --- | --- | --- |
| 对端 | 首个数据报来自新 IP 和端口时创建会话，分配 `connId` | 配置固定远端 `Address`、`Port`，可选本地 `BindAddress`、`BindPort` |
| 事件 | `OnAccept` 允许或拒绝新会话，通过后首包也触发 `OnReceive` | `OnConnect` 表示本地已准备就绪，`OnReceive` 只交付固定对端的数据 |
| 发送 | `Send(connId, data)`、`SendAll(data)` | `Send(data)` |
| 管理 | 查看会话数、枚举 ID、按 ID 查询地址、关联业务对象、主动移除会话 | 查询对端、停止、再次连接 |
| 离线 | 可选空闲超时，过期时 `OnClose` 带原因。再次收到数据时重新分配 ID | 未收到回复不能直接断定远端离线 |

UDP 没有 TCP 式握手。这里的“连接”和“会话”只表达组件管理的状态。设备 IP 或端口变化按新来源处理，业务身份由应用确认。

<a id="events"></a>

## 4. 事件订阅

**首版只保留 HP-Socket 风格的事件。** 使用 `+=` 注册，`-=` 撤销。多播入组决定节点能收到哪些网络数据，事件订阅决定应用中哪些处理器会收到通知。一个处理器退订不会使节点退组。不引入 `Subscribe`、消息 ID、主题、过滤器或独立路由对象。

```csharp
udp.OnReceive += HandlePacket;
udp.OnReceiveFailed += HandleReceiveFailure;

// 页面关闭时撤销自己的处理器，其他模块继续接收
udp.OnReceive -= HandlePacket;
udp.OnReceiveFailed -= HandleReceiveFailure;
```

### 4.1 事件清单

| 事件 | 适用组件 | 何时通知 |
| --- | --- | --- |
| `OnPrepareListen` | 两种 Server、`UdpNode` | 准备开始监听或绑定 |
| `OnPrepareConnect` | 两种 Client、`UdpCast`、`TcpAgent` | 准备向目标发起连接或建立固定目标通信 |
| `OnAccept` | 两种 Server | TCP 接入或 UDP 新会话，可拒绝 |
| `OnConnect` | 两种 Client、两种 Server、`UdpCast`、`TcpAgent` | TCP 已连通，或 UDP 本地通信已就绪。Server 在 `OnAccept` 通过并登记 ID 后才通知，欢迎消息可在这里发送。Client 的无参 `Connect()` 默认等到就绪后返回，Agent 按连接 ID 独立通知 |
| `OnReceive` | 全部 | UDP 每个完整数据报触发一次。TCP 分帧时每条完整消息触发一次，`Raw` 模式按字节片段触发 |
| `OnReceiveFailed` | 全部 | 本地接收出错、数据报超长、收到非法帧、等待完整帧超时或对端在半帧时结束发送。正常等待下一条消息期间不报错 |
| `OnSend`、`OnSendFailed` | 全部 | 已接受的发送请求完成或失败，能区分目标和本次请求 |
| `OnError` | 全部 | 观察运行期间的故障，包含操作、错误码、原生错误码、描述、相关地址或连接 ID、是否能继续。调用处已抛出的异常不重复通知 |
| `OnClose` | 两种 Server、两种 Client、`UdpCast`、`TcpAgent` | 某连接、会话或固定目标通信结束，给出关闭原因 |
| `OnShutdown` | 全部 | 组件本次运行结束，最后通知一次 |

### 4.2 一个事件参数，三个常用动作

| 场景 | 调用方式 | 约定 |
| --- | --- | --- |
| 收到数据 | `OnReceive += msg => msg.Reply("收到")` | 回复原始来源。多连接组件的 `msg.ConnectionId` 可用于稍后主动发送 |
| 接入控制 | `OnAccept` 中按业务规则调用 `e.Reject()` | 默认接受。只有需要拒绝时才调用 `Reject()` |
| 只看接收错误 | `OnReceiveFailed += e => Console.WriteLine(e.Message)` | 可进一步查看 `Operation`、`Code`、`Remote`、`ConnectionId` 和 `WillContinue`，未知来源时留空 |

同一事件按注册顺序通知。普通处理器没有返回值，接收处理器可用 `msg.Handled = true` 停止本条消息的后续通知。多连接组件用 `Disconnect(id)` 断开指定连接，单目标组件用 `Stop()`。

同一条 TCP 连接的接收回调按消息顺序逐次执行，其他连接能独立收发。一次通知中所有订阅者看到的 `msg.Data` 保持不变。需要在回调结束后保留数据时，先复制有效内容。退订允许已开始的一次通知完成，后续消息不再调用该处理器。

地址查询、`msg.Remote`、`msg.Destination` 和多播成员列表返回独立快照。即使旧程序修改了 IPv4 地址的数值，或改动了 IPv6 的作用域，组件保存的会话键和回复目标仍保持原值。读取地址会创建快照。只做回显时，用 `msg.Reply(msg.Data)` 即可。需要记录来源时，读一次 `msg.Remote` 并复用局部变量。

同一条服务端连接先审核，再通知连接就绪，之后才开始接收。不同连接的 `OnAccept` 和 `OnConnect` 可以并发执行，跨连接共享的字典或计数器需要线程安全。审核中的连接也占用 `MaxConnections` 名额。接入操作数与内核排队上限独立。在本机 Windows 1,024 条连接边建边回显时，单纯增大 `Backlog` 仍有超时，预先并行等待接入可明显改善。

`OnPrepareListen` 和 `OnPrepareConnect` 在准备阶段抛出的异常直接交给启动或连接的调用方。进入运行期后，处理器抛异常时，`OnError` 标明出错的业务事件，其他订阅者仍可执行。接入审核抛异常会拒绝本次接入。`OnError` 自身抛错只记诊断，不递归通知。

<a id="errors"></a>

### 4.3 IP 和端口已被占用，直接抛异常

**指定的本地地址和端口无法绑定时，启动调用直接抛出原始 `SocketException`。** 由应用决定提示用户、修改配置、稍后重试或结束程序。库不自动换端口、打开复用、关闭其他进程或反复重试。本地端口 `0` 表示请求系统分配端口，适用于没有指定固定源端口的客户端。

```csharp
using System.Net.Sockets;

using var server = new TcpServer("127.0.0.1", 9000);
try
{
    server.Start();
}
catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
{
    Console.Error.WriteLine("无法监听 TCP 127.0.0.1:9000，地址已被占用。");
    return;
}

Console.ReadLine();
```

示例只处理应用能明确判断的冲突，其他异常继续向上传递。跨平台按 [SocketErrorCode](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socketexception.socketerrorcode?view=net-10.0) 区分原因，诊断时保留 `NativeErrorCode`、操作阶段、TCP 或 UDP、地址族、本地端点和复用设置。不要解析系统错误文案或把 Windows 数字当作跨平台常量。

| 绑定时的错误 | 应用可以怎样提示 |
| --- | --- |
| `AddressAlreadyInUse` | 指定的地址与端口组合不可用，检查重复启动、通配监听或上一次服务是否已退出。动态分配失败时也可能是临时端口耗尽 |
| `AccessDenied` | 访问被拒绝，检查权限和系统限制。Windows 下也可能与已有独占绑定冲突，不能仅凭这个错误认定端口被占用 |
| `AddressNotAvailable` | 检查地址是否属于本机、网卡是否仍启用、IPv6 作用域是否正确 |

启动结果以实际 [Bind](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.bind?view=net-10.0)、TCP [Listen](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.listen?view=net-10.0) 和必要的入组操作为准。即使查询时端口空闲，其他进程也可能抢先绑定。**不提供保证可用的端口预检。** 失败后释放本次已取得的资源，回到 `Stopped`，`HasStarted` 为 `false`，允许修正配置后再次启动。没有成功启动的这一轮不触发 `OnClose`、`OnShutdown` 或重复的 `OnError`。

### 4.4 什么时候抛异常，什么时候看事件

| 发生了什么 | 能观察到的结果 |
| --- | --- |
| 参数错误、重复启动、对象已释放 | 分别抛 `ArgumentException` 系列、`InvalidOperationException`、`ObjectDisposedException`，调用点直接可见 |
| `Start`、`StartWithCast`、单目标 `Connect` 或显式入退组失败 | 在调用处抛出异常。系统套接字错误保留 `SocketException`。明确不支持的功能可抛 `PlatformNotSupportedException` |
| `TcpAgent.Connect` 提交前失败 | 参数校验、指定本地端口绑定等当场失败直接抛出，不产生有效 ID。此前接受的其他连接不受影响 |
| Agent 已接受连接请求，之后被拒绝或超时 | `OnError` 给出连接 ID、目标和原因。仅真正连通时触发 `OnConnect`。未建立的连接不再触发 `OnClose` |
| 单次 `Send` 或 `Reply` 遇到发送积压达到限额、连接 ID 已失效 | 返回 `false`，通过 `OnError` 给出拒绝原因，不产生发送完成事件。这类情况只影响当前目标 |
| 发送请求被接受 | `Send` 返回 `true`，之后在本机发送成功或失败时，分别通知 `OnSend` 或 `OnSendFailed`，两者只发生一个。对端是否已处理要靠业务回执确认 |
| UDP 超长包、TCP 非法帧或读取中连接被重置 | `OnReceiveFailed` 指出原因和是否继续。超长 UDP 丢整包并继续，TCP 致命故障只关闭该连接，随后通知一次 `OnClose` |
| TCP 半帧超过 `Timeouts.Frame` | `OnReceiveFailed` 报告 `FrameTimeout`，随后通知 `OnError` 和该连接的 `OnClose`。不交付半帧 |
| 按 `Timeouts.ReceiveIdle` 回收空闲连接或会话 | `OnClose` 给出 `IdleTimeout`。这是主动回收，不触发接收失败或通用错误 |
| 主动停止、TCP 正常关闭、对方没有发来数据 | 不报接收失败。UDP 链路丢包也不一定产生本机错误。主动取消已接受的发送时，`OnSendFailed` 标明 `Canceled`，避免误报为远端故障 |

`OnError` 汇总运行中的故障，专用失败事件供只关注某一类问题的程序使用。两者都订阅时，先通知专用事件，再通知 `OnError`，同一次故障只统计一次。主动取消不重复上报通用故障。

### 4.5 停机和重连

- `Stop()` 请求停止，允许在回调里调用。多次停止效果相同。需要确认本轮回调和本地资源均已结束时，从回调外等待 `StopAsync()`。它完成后不再收到本轮通知，也不保证其他进程没有占用端口。
- 停止期间不再接受新发送。每项已经接受的发送都要有成功、失败或取消结果。所有已建立连接的 `OnClose` 各发生一次，最后才是组件的 `OnShutdown`。
- 连接超时、主动停止、网络断开分别记录。单目标客户端等待上一轮停止完成后可再次连接。Agent 一条连接结束后可重新连接该目标，无需停掉整个 Agent。重连会分配新 ID，旧的消息片段、超时和关闭通知不能影响新连接。

<a id="tcp"></a>

## 5. TCP 功能清单

| 能力 | `TcpServer` | `TcpClient` | `TcpAgent` |
| --- | --- | --- | --- |
| 建立连接 | 监听指定地址与端口，限制最大连接数 | 主动连接一个目标，可指定本地地址和连接超时 | 主动连接多个目标，每条连接有独立 ID |
| 管理连接 | 枚举连接、查询对端、设置和读取业务对象 | 查询当前状态、本地和远端地址 | 按 ID 查询连接、对端和业务对象 |
| 发送 | `Send(connId, data)`、`SendAll(data)` | `Send(data)` | `Send(connId, data)`、`SendAll(data)` |
| 接收控制 | 按 ID 暂停和恢复 | 暂停和恢复当前连接 | 按 ID 暂停和恢复 |
| TCP 保活 | 对每条新接入连接生效 | 对本次连接及重连生效 | 对每条主动连接独立生效 |
| 断开 | 按 ID 断开，停止服务时关闭所有连接 | 断开、手动重连 | 断开指定目标，其他连接继续工作 |

**一对一与一对多。** `TcpServer`、`TcpAgent` 和 `UdpServer` 可用 `SendAll(data)` 向全部已连通的目标或已知 UDP 会话发送，返回已接受和被拒绝的数量。某个目标失败不影响其余目标。`Broadcast` 专指 IPv4 网络广播，`Multicast` 专指向多播组发送。

### 5.1 TcpAgent · 一个对象主动连接多台设备

同一个 Agent 可以连接多台设备，所有设备共用一套事件。下例假设两台设备都约定一行一条文本命令。

```csharp
using var agent = new TcpAgent { Framing = TcpFraming.Lines };

agent.OnConnect += e => agent.Send(e.ConnectionId, "读状态");
agent.OnReceive += msg => Console.WriteLine($"{msg.Remote} 返回 {msg.Text}");
agent.OnClose += e => Console.WriteLine($"{e.ConnectionId} 已关闭，原因是 {e.Reason}");
agent.OnError += e => Console.WriteLine(e.Message);

agent.Start();
agent.Connect("192.168.1.20", 9000, out var first);
agent.Connect("192.168.1.21", 9000, out var second);
Console.ReadLine();
```

- 只关心回复时，`Connect(host, port)` 可省略 `out` 参数。需要单独控制时保存连接 ID。连接请求成功受理后才能使用返回的 ID，等 `OnConnect` 再发送。
- `Send(first, data)` 只发给第一台，`SendAll(data)` 发给所有已连通的设备，`Disconnect(first)` 只断开第一台。旧 ID 不会指向重连后的新设备。
- 同一台设备可以建立多条连接。通过 `ConnectionId` 区分连接，业务名称可绑定到对应 ID。某台设备超时，不影响其他设备的事件或收发。

<a id="framing"></a>

### 5.2 TCP 粘包和半包怎么处理

[TCP 传递有序字节流](https://www.rfc-editor.org/rfc/rfc9293.html#section-3.7)，应用每次发送的边界不会随字节一起交付。连续发两条，接收方可能一次读到两条（粘包），也可能只读到第一条的一部分（半包）。**要让一次 `OnReceive` 对应一条消息，双方必须约定消息边界。**

两端都由自己开发，建议用 `LengthPrefix`，文本中可以含换行，也能传图片或采样数据。设备要求一行一条命令时用 `Lines`。已有设备按它的协议选择，不能单方面加长度头。`TcpServer`、`TcpClient` 和 `TcpAgent` 共用 `Framing`，所有模式都沿用 `OnReceive`。

```csharp
// 两端分别在 Start() 或 Connect() 前设置
server.Framing = TcpFraming.LengthPrefix;
client.Framing = TcpFraming.LengthPrefix;

// 服务端收到完整消息后回复，库负责给回复加上相同格式的长度头
server.OnReceive += msg => msg.Reply("收到");
```

| 模式 | 适合什么 | 发送、接收约定 |
| --- | --- | --- |
| `Raw`（默认） | 自行解析协议或连续字节流 | 不增加任何内容，不保证消息边界。一次读取可能停在汉字的几个字节之间，应使用 `msg.Data` 处理连续字节 |
| `Lines` | 单行指令、仪表、文本调试 | 一次 `Send` 或 `Reply` 提交一行正文，库追加 LF。接收支持 LF 和 CRLF，回调去掉行尾。正文含换行时拒绝发送，避免拆成多条 |
| `FixedSize(n)` | 每条记录长度相同的采样数据 | 每满 n 字节交付一次。单条发送编码后恰好为 n 字节才接受 |
| `LengthPrefix` | 变长文本和二进制消息 | 4 字节无符号大端长度头，只计正文的字节数。发送自动加头，接收只交付正文 |

**长度按编码后的字节数计算。** 同一句“收到”，UTF-8 正文占 6 字节，长度头是 `00 00 00 06`。显式指定 GBK 后正文占 4 字节，长度头是 `00 00 00 04`。两次回复都无需手动计算长度。长度头只描述大小，双方仍要约定正文编码。

`Lines` 按单字节 LF（`0A`）分行，适用于 UTF-8、GBK 等兼容该分隔规则的编码。该模式下若指定 UTF-16 等不兼容的编码，发送时明确报错。需要在正文中保留换行或传任意编码时，可由双方约定 `LengthPrefix`。

### 5.3 一次读到两条半，触发几次回调

以 `Lines` 为例，下面三次读取来自同一条 TCP 连接。`\n` 表示换行。

| 本次读到的字节 | 当次触发的 `OnReceive` | 留到下一次的内容 |
| --- | --- | --- |
| `REA` | 0 次 | `REA` |
| `D\nSTOP\nNE` | 2 次，依次收到 `READ` 和 `STOP` | `NE` |
| `XT\n` | 1 次，收到 `NEXT` | 无 |

每条连接独立判断消息边界，断开后不会把残留数据拼到下一条连接。长度头、正文、行尾或多字节字符被分开时，等完整帧到齐再交付。完整帧后紧跟另一帧时，按顺序分别交付。

用 `MaxFrameBytes` 限制分帧模式下的正文大小。长度头宣告超限、未换行的正文超限，或对端结束发送时还剩半帧，触发 `OnReceiveFailed`，不交付残缺消息，随后关闭该连接。

### 5.4 短连接、半关闭与慢客户端

- 对端发完立即正常关闭时，先按顺序交付已经收到的完整消息，再通知一次 `OnClose`。若末尾还剩半帧，完整消息仍要交付，随后报告半帧错误。
- 对端只关闭发送方向（FIN）时，仍允许最后一条完整请求的回调调用 `Reply`。等待已接受的回复完成或达到关闭时限后结束连接。连接被强制重置（RST）时，未完成的发送按失败结束，不自动重发。参见 [TCP 半关闭](https://www.rfc-editor.org/rfc/rfc9293.html#section-3.6.1)。
- 同一连接同时发起的多条消息不能相互穿插。整条消息提交给本机协议栈后才触发一次 `OnSend`。每条连接的待发数据有上限，单个慢客户端不能拖住群发中的其他目标。
- 连接超时覆盖同一次连接请求的所有候选地址，不能把每个候选地址的等待时间都算成一次完整超时。连接建立后，接收空闲与连接超时分别判断。已连接状态只代表最近已知状态，不保证对端仍在线。

<a id="keepalive"></a>

### 5.5 TCP 保活 · 设备突然断电，多久能发现

**首版支持系统 TCP KeepAlive，默认关闭。** 对端断电或中间网络中断时，本机可能一直收不到关闭通知。开启后，本机 TCP 协议栈会在连接空闲时发探测。健康设备即使几小时不发业务数据，也能保持连接。探测不会触发业务的 `OnReceive` 或 `OnSend`，也不更新 `LastReceivedAt`。

`TcpServer`、`TcpClient`、`TcpAgent` 共用以下设置，在启动或连接前配置。只写第一行就能使用系统的保活参数。系统默认等待时间可能长达数小时，设备监控可以显式指定后面三项。

```csharp
client.KeepAlive = true;
client.KeepAliveTime = TimeSpan.FromSeconds(30);     // 空闲多久后开始探测
client.KeepAliveInterval = TimeSpan.FromSeconds(5);  // 没有回应时隔多久再探测
client.KeepAliveRetryCount = 3;                     // 连续无回应的探测次数上限
```

**30 秒、5 秒、3 次是示例值。** 假设连接一直空闲、没有等待确认的数据、探测全部无响应，按常见时序估算，在第 30、35、40 秒探测，约第 45 秒可能判定失效。起点是连接进入空闲的时刻，不能承诺从拔网线起恰好 45 秒关闭。有数据等待确认时，TCP 重传等规则会影响断线时间。参见 [RFC 9293 §3.8.4](https://www.rfc-editor.org/rfc/rfc9293.html#section-3.8.4) 和 [Linux TCP 选项](https://man7.org/linux/man-pages/man7/tcp.7.html)。

| 想发现什么 | 应使用的机制 |
| --- | --- |
| 设备突然掉电，空闲连接仍显示在线 | 开启本端 TCP 保活。对端应用无需添加应答代码，双方都想主动探测时各自开启 |
| 设备的 TCP 仍能应答，但业务程序卡死 | 按设备协议发送状态查询并设置应答期限。库不擅自发送 `PING`，也不要求已有设备修改协议 |
| 设备在线但长期无业务数据，需要释放连接 | 设置 `Timeouts.ReceiveIdle` 或根据 `LastReceivedAt` 自行判断。正常保活应答不会延长业务空闲期限 |
| 首次连接迟迟无法建立 | 用连接超时。保活只检查已建立的连接 |

**断开怎样通知。** 系统报告连接失效后，按实际失败的读写操作通知，最终每条连接只触发一次 `OnClose`。保留系统错误与连接 ID。仅凭超时、重置等通用错误无法确认是保活失败时，按实际错误报告，避免误判为设备断电。其他连接继续工作，库不自动重连。

**配置怎样生效。** 三个细项都可省略，未指定的项沿用系统值。显式设置细项时需开启 `KeepAlive`，否则启动或连接时提示配置冲突。保活时长使用正整数秒的 `TimeSpan`，次数使用正整数。配置无效时抛出参数异常，不静默截断。重连后重新应用配置。

**平台不支持怎么办。** 遵循[跨平台规则](#platform)。能在构建时判断的专用选项尽早报错。需要查询实际运行环境的选项，在启动或连接处报告具体失败项。服务端若只在新连接上发现设置失败，拒绝该连接并通过 `OnError` 报告原因，不影响监听和已有连接。详见[跨平台保活验收](SOCKET-ISSUES.md#keepalive)。

<a id="platform"></a>

## 6. 跨平台与复用

目标平台为 Windows、Linux、macOS。Windows、Ubuntu 实体机和 Ubuntu WSL2 的已验收范围见[平台清单](SOCKET-ISSUES.md#matrix)。macOS 尚未实测。

| 功能 | 用户能依赖的约定 |
| --- | --- |
| IPv4 / IPv6 | 单播、TCP 和多播覆盖两种地址族。[IPv6 无广播地址](https://www.rfc-editor.org/rfc/rfc4291.html)，IPv6 节点请求广播时明确拒绝 |
| 地址复用 | 默认不主动共享绑定，Windows 普通监听优先独占。需要共享时，在启动前显式设置 `ReuseAddressPolicy = ReuseAddressPolicy.ReuseAddress`。不允许在发生冲突后自行开启复用 |
| 同端口多播 | 目标平台支持时，各接收组件显式复用同端口并入组。要验证实际投递，分别加入不同组时不得串组。缺少分组所需的目的地址或网卡信息时明确报错 |
| 端口复用与分流 | 提供 Linux 专项选项 `ReusePort`，让多个监听者分摊同一端口的流量。单播复用绑定不承诺各接收者都得到副本 |
| 不支持的能力 | `ReusePort` 带 Linux 平台标注。本项目将 CA1416 视为编译错误，使用方可在 `WarningsAsErrors` 中加入 CA1416。只能在运行时知道的网卡、权限、地址族或系统限制，在对应操作时明确失败，禁止静默忽略 |

端口号相同未必冲突。TCP 与 UDP、IPv4 与 IPv6、通配地址与指定网卡、双栈设置和复用选项都可能改变绑定结果。固定目标的远端端口与本地 `BindPort` 分开处理。

| 平台 | 尤其需要注意 |
| --- | --- |
| Windows | 独占绑定有时表现为访问被拒绝。UDP 可能在接收时报告早先发送引起的端口不可达，不能把它当成某台设备建立过连接又掉线。[绑定规则](https://learn.microsoft.com/en-us/windows/win32/winsock/using-so-reuseaddr-and-so-exclusiveaddruse) · [recvfrom](https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-recvfrom) |
| Linux | 共享监听分流有内核与用户身份限制。通配绑定要防止收到其他组件加入的多播组。接收广播需分别验证指定 IP 和通配地址。[socket(7)](https://man7.org/linux/man-pages/man7/socket.7.html) · [IP_MULTICAST_ALL](https://www.man7.org/linux/man-pages/man2/ip_multicast_all.2const.html) |
| macOS | 单独验证双栈冲突、指定多播接口、空闲收包时停止，以及打包应用的本地网络权限。回环成功不能代替局域网验收。[Apple 套接字选项](https://developer.apple.com/library/archive/documentation/System/Conceptual/ManPages_iPhoneOS/man2/setsockopt.2.html) · [本地网络隐私](https://developer.apple.com/documentation/technotes/tn3179-understanding-local-network-privacy) |

IPv4 多播回环在 Windows 侧由接收端控制，在 POSIX 侧由发送端控制，见 [Winsock 多播选项](https://learn.microsoft.com/en-us/windows/win32/winsock/ipproto-ip-socket-options)。具体的复现条件、已关闭问题的处理结论及未解决风险见[开源问题与验收清单](SOCKET-ISSUES.md)。

## 7. 用这些场景检查功能是否齐全

1. **局域网发现**。一个节点广播发现请求，三台设备分别单播回复，调用方能直接取得每台设备的来源地址再单独发命令。
2. **同端口多组**。同一个来源向 A、B 两组发送，接收端能识别目的组。退出 A 后继续收到 B，普通单播不受影响。
3. **多个业务模块**。两个模块都用 `OnReceive +=` 收包。撤销其中一个处理器后，另一个仍能收到数据，网络成员关系保持不变。
4. **固定目标**。`UdpClient` 连续发送给一个设备，`UdpCast` 连续发送给一个组。两者都无需每次重复填写地址。
5. **设备会话**。`UdpServer` 接到新设备的第一包时先通知接入，再交付首包。会话过期时通知关闭，旧 ID 不能发给新设备。
6. **异常恢复**。收到超长 UDP 包时只报失败，接着来的正常包仍触发 `OnReceive`。主动停止不会制造接收失败通知。
7. **多连接控制**。服务端可以按 ID 回复、向全部连接发送、单独断开一条连接，其他客户端继续通信。
8. **主动连接多台设备**。`TcpAgent` 同时连接 A、B、C，B 超时时能知道失败目标。A、C 继续收发。B 重新连接后获得新 ID，旧 ID 无法再发送。
9. **第一次用错端口**。两个同协议、同地址族、同一具体 IP 和固定端口的普通监听者发生冲突，第二个在启动处捕获 `SocketException`。确认无自动改端口、无残留监听、无重复错误事件。解除占用后，同一对象可再次启动。
10. **原样回复**。两个设备分别用 UTF-8 和 GBK 发送“收到”，另一个设备发送二进制数据。接收端对三份数据一律按字节回传。每台设备收到的字节都与自己发出的一致，长度也不变。
11. **粘包与半包**。把同一组完整消息一次送达、逐字节送达，或在长度头、中文字符、CRLF 中间分开送达。分帧模式下，回调次数、顺序和正文均与原消息一致。
12. **单次指定编码**。同一条连接依次用默认编码、指定 GBK、默认编码回复“收到”。长度前缀模式下三条正文分别是 6、4、6 字节，互不影响。
13. **残帧和超限**。先发送一条完整帧，再发送半帧并结束发送。第一条正常交付，第二条只报接收失败。另测超限长度头，收到头后立即报告失败，不等待正文。
14. **空闲与失联**。让两台设备同时保持业务静默，其中一台断电。健康设备应继续收发，失联设备只关闭一次。另测设备业务线程停住但 TCP 仍应答的场景，不能把保活成功视为业务健康。
15. **从默认值到自定义配置**。只传端口即可启动回显服务。停止后仅开启保活，核对两条新连接都采用系统参数。再单独修改探测间隔，核对其他参数未变。平台不支持时能定位到该设置。
16. **慢速半帧与空闲回收**。设 `Frame` 为 10 秒、`ReceiveIdle` 为 30 秒。连接 A 每 3 秒发一个字节但不结束该行，应按半帧超时处理。连接 B 一直不发业务数据但响应保活，应按空闲回收处理。两者分别核对关闭原因及事件顺序。

<a id="compare"></a>

## 8. 对照成熟库后，哪些功能值得补

**已确认七个组件、事件订阅方式和文本回复的编码规则。** 以下按常见问题排列，API 名称以本库预览版为准。参考列给出原库入口，方便核对功能来源。

### 8.1 预览版已覆盖

| 实际问题 | 之前的覆盖情况 | 使用入口 | 参考 |
| --- | --- | --- | --- |
| 第一条消息怎样发出去、回给谁 | 需要手动编码、找地址或连接 ID | 构造时直接传地址与端口，`Send("你好")`、`msg.Text`、`msg.Reply(...)`。回复动作是本库的简化建议 | [SimpleUdp](https://github.com/jchristn/SimpleUdp)、[SuperSimpleTcp](https://github.com/jchristn/SuperSimpleTcp) |
| 文本为什么只收到半行 | 已有原始流和长度前缀 | 加 `Lines` 和 `FixedSize(n)` 两种常用模式，仍用同一个接收事件 | [HPSocket.Net 数据接收适配器](https://github.com/int2e/HPSocket.Net)、[TouchSocket 分帧选择](https://www.touchsocket.net/docs/current/adapterdescription) |
| 哪个设备很久没回数据，哪个还在等发送 | 已有连接 ID、地址和暂停接收，缺少统一查询 | `GetConnection(id)` 一次查看状态、地址、已连接时长、最近接收时间、待发送字节和接收是否暂停。状态失效返回空值 | [IAgent](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/IAgent.cs) 的 `GetConnectPeriod`、`GetSilencePeriod`、`GetPendingDataLength`、`GetReceiveState` |
| 怎样知道回调属于哪台业务设备 | 已有业务对象关联，缺少建连时的入口 | `agent.Connect(host, port, out id, tag: "温度计一号")`，从首个连接事件起可读取 `e.Tag`，接收时读 `msg.Tag` | [IAgent.Connect 和 GetExtra](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/IAgent.cs) |
| 机器上有两张网卡，如何让各设备走不同出口 | UDP 已有指定网卡，Agent 只写了目标地址 | Agent 可给单次 `Connect` 指定本地 IP 和端口。接受主机名，保留原始主机名和实际远端 IP | [IAgent.Connect 与 GetRemoteHost](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/IAgent.cs) |
| 停止后何时可以重开端口 | 已有停止与最后通知，缺少可等待的完成信号 | 保留 `Stop()`，提供 `await StopAsync()` 等待本组件关闭完成，`WaitAsync()` 只等待退出。重新绑定仍可能受系统或其他进程影响 | [ISocket](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/ISocket.cs) |
| 空闲长连接如何发现对端失联 | 原草案只有关闭通知 | 三个 TCP 组件统一采用 `KeepAlive` 开关，继承 HP-Socket 的时间与间隔命名，另提供探测次数 | [ITcpServer](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/ITcpServer.cs)、[ITcpClient](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/ITcpClient.cs)、[ITcpAgent](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/ITcpAgent.cs) |

例如要查一台设备是否长时间没回应，只读一次状态即可。最近收到数据的时间和连接建立时间分开显示，避免把持续发送误认为对方仍有回复。

```csharp
var info = agent.GetConnection(id);
if (info != null)
    Console.WriteLine($"{info.Tag} 上次接收 {info.LastReceivedAt}，还有 {info.PendingBytes} 字节待发送");
```

### 8.2 有明确场景再开放

| 功能 | 使用场景及建议 | 参考 |
| --- | --- | --- |
| 正常断开与立即中止 | 日常用 `Disconnect(id)`，故障处理另设 `Abort(id)`，减少记忆布尔参数含义的负担 | [IServer.Disconnect](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/IServer.cs) |
| 批量清理静默或超时连接 | 服务端管理大量长连接时才需要。先提供查询，明确静默定义后再开放批量断开 | [IServer](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/IServer.cs) 的 `DisconnectSilenceConnections` 和 `DisconnectLongConnections` |
| 组合发送、先看包头再按长度读取 | 自定义二进制协议可能需要 `SendPackets`、`Peek` 和 `Fetch`。普通程序先用预设分帧 | [IAgent](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/IAgent.cs)、[ITcpPullAgent](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/ITcpPullAgent.cs) |
| 传小文件、UDP 主动探测 | 文件传输需要双方约定格式，主动探测需要设备配合。先不纳入通用收发流程 | [ITcpClient](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/ITcpClient.cs)、[IUdpServer](https://github.com/int2e/HPSocket.Net/blob/develop/src/HPSocket.Net/IUdpServer.cs) |

### 8.3 保留的产品边界

- 组件分工、连接 ID 和事件名称参考 [HP-Socket](https://github.com/ldcsaa/HP-Socket)、[HPSocket.Net](https://github.com/int2e/HPSocket.Net)。独立 `UdpNode` 与 `UdpCast` 保留，入退组操作也参考 [.NET UdpClient](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.udpclient.joinmulticastgroup?view=net-10.0) 和 [DotNetty](https://github.com/Azure/DotNetty/blob/dev/src/DotNetty.Transport/Channels/Sockets/IDatagramChannel.cs)。
- 本库简化了事件参数和返回方式，并增加专用失败事件。目标是用法熟悉，不承诺 HP-Socket 的源码兼容或 HP Pack 线协议兼容。
- 首版暂不纳入自动重连、业务心跳、可靠 UDP、TLS、HTTP、WebSocket 或主题路由。底层使用 C# 原生 Socket。接收缓冲区向数组池借用，发送出现积压时使用 [SpscBuffers](https://github.com/zhaoyunsss/SpscBuffers) 管理待发送请求。性能数据见[原生 Socket 对照](benchmarks/README.md)。
