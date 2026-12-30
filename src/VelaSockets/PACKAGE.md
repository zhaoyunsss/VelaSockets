# VelaSockets

[项目主页](https://github.com/zhaoyunsss/VelaSockets) · [MITNC-1.0](https://github.com/zhaoyunsss/VelaSockets/blob/main/LICENSE)

安装包和命名空间均使用 `VelaSockets`。

基于 `System.Net.Sockets` 的 TCP / UDP 事件通信库，支持 .NET 8 和 .NET 10。请同时提供 [SpscBuffers](https://github.com/zhaoyunsss/SpscBuffers) 0.1.0 所在的 NuGet 源。离线发行包已包含该依赖及许可。

## 收到什么就回复什么

```csharp
using VelaSockets;

await using var server = new TcpServer("127.0.0.1", 9000);
server.OnReceive += msg => msg.Reply(msg.Data);
server.OnError += e => Console.Error.WriteLine(e.Message);
server.Start();
Console.ReadLine();
```

在另一个控制台中连接。只在本机测试可保持回环地址不变。

```csharp
using VelaSockets;

await using var client = new TcpClient("127.0.0.1", 9000);
client.OnReceive += msg => Console.WriteLine(msg.Text);
await client.ConnectAsync();
client.Send("Hello");
Console.ReadLine();
```

默认 TCP 是字节流。需要完整消息时，启动前让服务端与客户端都设置 `Framing = TcpFraming.LengthPrefix`。一行一条指令可用 `TcpFraming.Lines`，定长记录可用 `TcpFraming.FixedSize(128)`。用 `TcpAgent` 可同时管理多条主动连接。

## UDP 收发

```csharp
using VelaSockets;

await using var node = new UdpNode(9000);
node.OnReceive += msg => Console.WriteLine($"{msg.Remote}  {msg.Text}");
node.Start();
node.Send("127.0.0.1", 9000, "Hello");
Console.ReadLine();
```

固定对端可用 `UdpClient`，管理设备会话可用 `UdpServer`。节点还支持 `Broadcast`、`JoinGroup`、`Multicast` 和 `LeaveGroup`。固定多播或广播目标可用 `UdpCast`。

## 关键约定

- `OnReceive` 同步执行。需要保留数据时，在回调内先用 `msg.Data.ToArray()` 复制。文本默认 UTF-8，回复可用 `msg.Reply(text, encoding)` 单次指定编码。
- 端口占用等启动错误直接抛出。运行中的错误会触发 `OnError`，另有 `OnReceiveFailed`、`OnSendFailed` 和 `OnClose`。
- `Send` 或 `Reply` 返回 true 表示受理。发送积压达到限额时可能返回 false。每条已受理的请求完成后通知本地成功或失败。需要确认业务处理结果时请约定回执。
- `Stop()` 可在回调内请求停止。在回调外用 `await StopAsync()` 或 `await using` 确认停止完成。
- 常用 TCP 开关包括 `KeepAlive` 与 `NoDelay`。其余配置见 `Limits`、`Timeouts`、`SocketOptions`。Linux 的 `ReusePort` 用于端口分流。
