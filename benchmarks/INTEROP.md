# 双机互通与离线安装验收

[运行示例](../samples/TwoMachines/Program.cs) · [命令与参数](../README.md) · [独立性能对照](RESULTS.md) · [早期 Wi-Fi 传输记录](WIFI.md)

## 运行环境

本次互通测试使用 0.1.0-preview.2 源码，当时的包名是 `SpscSockets`，依赖 SpscBuffers 0.1.0。测试目标是确认打包后的应用能和另一台机器上独立构建的程序通信。运行日期为 2026 年 12 月 29 日。

| 环境 | 实际验证 |
| --- | --- |
| Windows x64 | 从源码构建 .NET 8 和 .NET 10，两个目标各通过 103 项 xUnit 测试。全新缓存的 C# 12 使用方项目在两个目标下均通过离线装包和示例运行 |
| Ubuntu 24.04.4 x64 实体机 | 用 SDK 10.0.405 离线还原并编译两个目标。使用 .NET 10.0.16 运行 xUnit 和 Linux 自包含程序中的同一套测试，各通过 103 项。另在隔离的 .NET 8.0.34 下运行 103 项测试和入门示例，全部通过 |
| Ubuntu WSL2 | 从源码独立构建 .NET 10 目标，103 项测试通过。WSL2 的网络能力单独记录，不能替代实体机验证 |

三处均为 Release 构建。不同操作系统特有的测试有适用条件，例如 Linux 端口分流。通过总数包含不适用时提前返回的测试。Ubuntu 实体机安装了 [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/thank-you/sdk-10.0.405-linux-x64-binaries-targz) 和随附运行时。[.NET 8 已结束支持](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)，此次仅把[官方 Linux x64 运行时](https://dotnet.microsoft.com/en-us/download/dotnet/thank-you/runtime-8.0.34-linux-x64-binaries-targz)解压到临时目录用于兼容性测试，测试完成后移除。两个下载文件在两端均按微软公布的 SHA-512 核对。

离线 ZIP 的 SHA-256 为 `596bab84b95d6e9fc521d199958230d835a2f8a94c661ca99907c2e68571e11e`。其中通信库包的 SHA-256 为 `2ff257b2c27ac6463e21c26abeed1e0cb93af149e565a83b847c892542b62b5e`。这些哈希用于核对本次实际传输和测试的文件，重新打包后的 ZIP 可能不同。

## 直接连接两台机器

Windows 客户端使用空的包缓存，只从本地 ZIP 解出的源安装 NuGet 包。客户端项目不引用库的源码，使用的 DLL 与 Windows Release 构建产物哈希一致。服务端由 Ubuntu 上的 SDK 从源码编译。测试流量从 Windows 网卡直连 Ubuntu 网卡，服务使用两端约定的 IPv4 地址和临时端口号，SSH 仅用于部署和启动。没有利用网速来估算库的封装开销。

| 客户端 → 服务端 | UDP 单播 | TCP 群发回显 | 服务端核对 | 退出码 |
| --- | --- | ---: | --- | --- |
| Windows .NET 8 → Ubuntu .NET 10 | GBK 查询及回复通过 | 8 × 128 条 | 1,032 帧，8 条连接关闭 | 双方均为 0 |
| Windows .NET 10 → Ubuntu .NET 10 | GBK 查询及回复通过 | 8 × 128 条 | 1,032 帧，8 条连接关闭 | 双方均为 0 |

在允许访问内网前，Windows .NET 8 的一次尝试在第一条 UDP 请求后等待超时，没有进入 TCP 阶段。允许该客户端访问测试机后，用原来的监听端口重试成功。表中记录的是实际完成的两次互通，不代表 UDP 保证送达。

1. UDP 客户端明确指定代码页 936，服务端按同一编码读取“查询设备”，再用 `Reply("设备在线", gbk)` 回复。客户端检查实际来源端点和中文内容。
2. TCP 的 `TcpAgent` 建立 8 条连接。每条都先接收欢迎语，发送自己的设备名并核对回显，所以服务端会比群发数量多回显 8 帧。
3. 每轮 `SendAll` 的受理数必须为 8。客户端逐连接检查消息序号和完整的 UTF-8 文本。长度前缀是 4 字节大端正文长度。正文包含换行，最后一条超过 72 KiB，需多次读取。重复、缺失或顺序错误会导致验证失败。
4. 连接两端逐一核对系统读回的保活设置，空闲 30 秒、探测间隔 5 秒、重试 3 次。验证的是配置生效，实际断电后的失联检测时间尚未测量。

## 复现

上述互通和哈希记录对应 0.1.0-preview.2。0.1.0-preview.3 更新了项目和打包信息。从 0.1.0-preview.4 开始，包名、程序集和命名空间统一使用 `VelaSockets`。新 ZIP 包含两个包及各自的许可。

在已装对应 SDK、目标包和运行时的机器上，从源码根目录执行以下命令。每次离线检查都在 `artifacts` 下创建独立使用方项目和空缓存，检查文件哈希、许可、平台诊断、正常构建以及 TCP、Agent、UDP 和回环多播示例。

```powershell
pwsh -File Pack.ps1
pwsh -File tests/VerifyPackage.ps1 -Framework net10.0
pwsh -File tests/VerifyPackage.ps1 -Framework net8.0
```

[离线检查脚本](../tests/VerifyPackage.ps1) 只使用本机回环。要重跑跨机步骤，在两台机器上分别按[入门说明](../README.md)运行 TwoMachines。要检查安装后的 NuGet 客户端，可以在独立控制台项目中复制 TwoMachines 的 Program.cs，引用生成的 VelaSockets 包并运行同样的 connect 命令。

## 尚未覆盖

广播和多播使用了本机测试，真实网卡间的广播、多播和多网卡选路仍需在所用网络确认。当前没有 macOS 实机结果。Wi-Fi 信号、系统调度和对端行为都会影响整条链路。有关单独计算事件和分帧成本的方法，见[性能测试说明](README.md)。
