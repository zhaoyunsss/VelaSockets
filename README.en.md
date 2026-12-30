# VelaSockets

[简体中文](README.md) · **English** · [MITNC-1.0](LICENSE)

VelaSockets is an event-driven TCP and UDP library built on `System.Net.Sockets` for .NET 8 and .NET 10. Subscribe to `OnReceive` and call `msg.Reply(...)` to send a response back to the sender. The package ID and C# namespace are both `VelaSockets`.

## Try it locally

Use the .NET 10 SDK. This example starts both ends on loopback, checks the responses, and exits. Add `-- tcp`, `-- agent`, `-- udp`, or `-- multicast` to run a single example. Multicast requires an interface that supports it.

```sh
git clone https://github.com/zhaoyunsss/VelaSockets.git
cd VelaSockets
dotnet run --project samples/QuickStart -c Release -f net10.0
```

## Echo a complete TCP message

Run this server in one console application.

```csharp
using VelaSockets;

await using var server = new TcpServer("127.0.0.1", 9000) { Framing = TcpFraming.LengthPrefix };
server.OnReceive += msg => msg.Reply(msg.Data);
server.OnError += e => Console.Error.WriteLine(e.Message);
server.Start();
Console.ReadLine();
```

Run the client in another console and press Enter after the reply arrives.

```csharp
using VelaSockets;

await using var client = new TcpClient("127.0.0.1", 9000) { Framing = TcpFraming.LengthPrefix };
client.OnReceive += msg => Console.WriteLine(msg.Text);
client.OnError += e => Console.Error.WriteLine(e.Message);
await client.ConnectAsync();
if (!client.Send("Hello")) Console.Error.WriteLine("Send rejected");
Console.ReadLine();
```

TCP defaults to a raw byte stream. A read can contain part of a message or several messages. Both ends above use a four-byte big-endian payload length. For line-oriented protocols use `TcpFraming.Lines`. For fixed records use `TcpFraming.FixedSize(128)`.

## Choose a component

| Component | Use it to |
| --- | --- |
| `TcpServer` | Accept connections and send to one or all clients |
| `TcpClient` | Connect to one TCP server |
| `TcpAgent` | Manage many outbound TCP connections by ID |
| `UdpNode` | Send and receive unicast, broadcast, and multicast datagrams on one port |
| `UdpServer` | Track UDP peers by endpoint |
| `UdpClient` | Exchange datagrams with one peer |
| `UdpCast` | Use a fixed multicast group or broadcast address |

See the [complete examples](samples/QuickStart/Program.cs) and [two-machine test](samples/TwoMachines/Program.cs).

## Handling data and errors

- Receive callbacks run synchronously. If you need to keep the payload, copy it with `msg.Data.ToArray()` during the callback. Text defaults to UTF-8. Pass a different encoding to `msg.Reply(text, encoding)` when needed.
- A bind conflict throws a `SocketException` at startup. Subscribe to `OnReceiveFailed`, `OnSendFailed`, or the combined `OnError` event for runtime errors.
- A successful `Send` or `Reply` means the operation was accepted. Check `OnSend` or `OnSendFailed` for local completion. Use an application-level acknowledgement when you need proof of delivery.
- Configure `KeepAlive`, `NoDelay`, and queue limits before startup. Guard Linux-only `ReusePort` with `OperatingSystem.IsLinux()`.
- Use `Stop()` inside callbacks. Await `StopAsync()` outside callbacks to wait for shutdown.

## Build, test, and package

**Upgrading from preview.3 or earlier?** Replace the old `SpscSockets` package or project reference with `VelaSockets`. Update imports to `using VelaSockets;`, change fully qualified type names, and rebuild. All seven components keep their class names, methods, and events.

Reference [VelaSockets.csproj](src/VelaSockets/VelaSockets.csproj) directly or build a local NuGet feed. The [pinned SpscBuffers dependency](third_party/SpscBuffers/README.md) ships with the repository. When referencing the project from another repository, add `third_party/SpscBuffers` to that project's package sources.

```sh
dotnet test tests/VelaSockets.Tests -c Release -f net10.0
pwsh -File Pack.ps1
pwsh -File tests/VerifyPackage.ps1 -Framework net10.0
```

The offline ZIP in `artifacts` includes both packages, their licenses, and SHA-256 checksums. See the [native Socket comparison](benchmarks/RESULTS.md), [repeat measurements](benchmarks/STABILITY.md), and [Windows–Linux interoperability report](benchmarks/INTEROP.md) for test methods, results, and limitations.

VelaSockets uses the [MIT + NO CLAUDE License (MITNC-1.0)](LICENSE). SpscBuffers retains its [original license](third_party/SpscBuffers/LICENSE).
