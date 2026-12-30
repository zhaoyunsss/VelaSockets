# 如何衡量封装开销

[同机与应用层结果](RESULTS.md) · [Windows 数据](results/windows-net10.json) · [Ubuntu 实体机数据](results/linux-net10.json) · [每项修改的前后对照](COMPARISON.md) · [离线包与双机验收](INTEROP.md) · [两机 Wi-Fi 记录](WIFI.md) · [基准程序](VelaSockets.Benchmarks/Program.cs)

按问题选择测试。想知道分帧、编码或事件分发本身花多少时间，看应用层单项计时。想知道封装后还剩多少吞吐，看同机原生对照。想验证两台机器是否收到同样的数据，看跨机记录。各测试在 Release 下运行。

## 本次结果怎么看

从 0.1.0-preview.4 起，测试程序把库这一组标为 `VelaSockets`。旧版原始 JSON 保留采集时的 `SpscSockets` 标签。[读取脚本](Read-BenchmarkRun.ps1) 在内存中统一两个名称，报告中的数据仍对应各自的实测版本。

0.1.0-preview.2 的 21 项主测试中，以同一台机器的原生 Socket 为 100%，Windows 的吞吐比中位数为 98.9%，Ubuntu 为 98.7%。每操作 CPU 时间比的中位数为 101.4% 和 101.1%。不同场景权重相同，不能由此推断某个实际应用固定损失 1%。

- Windows 的 64 B TCP 回显在主测试中为 88.8%，同一轮配对比较为 95.7%。缩短轮换间隔后分别为 103.0% 和 101.2%。主测试的 P99 从原生 114.9 μs 增至库的 133.7 μs。这个场景的长尾需要结合目标机器的负载再判断。
- Windows 的 8 路 64 B TCP 快速轮换得到 115.0%，但原生两次测量的差异中位数也达到 24.8%，同轮配对结果为 101.1%。这组数据不适合用来宣称库比原生快。
- Ubuntu 的 8 路 TCP 回显在主测试和快速轮换中分别为 92.9% 和 96.7%，固定对端 UDP 分别为 94.4% 和 96.9%。这些小包场景仍有可观察的开销。
- 直接使用二进制数据或连接 ID 的订阅回调在应用层计时中未测到新增托管分配。示例中读取一次 IPv4 端点快照会分配 72 B，把 60 B 的正文解码成字符串会分配 80 B。实际解码成本取决于编码和内容。

## 1. 应用层单项计时

```sh
dotnet build benchmarks/VelaSockets.Benchmarks -c Release -f net10.0
dotnet benchmarks/VelaSockets.Benchmarks/bin/Release/net10.0/VelaSockets.Benchmarks.dll --managed --rounds=7 --warmup=600 --ms=260 --out=artifacts/benchmarks/managed.json
```

[ManagedWorkload](VelaSockets.Benchmarks/ManagedWorkload.cs) 使用正式代码。准备阶段创建没有绑定的套接字，仅用于提供事件的连接上下文。计时区间内不调用 Bind、Connect、Send 或 Receive。每批 256 条，先预热各项，再逐轮反向排列，核对接收内容相关的累加值。按实际消息数计算纳秒数和 `GC.GetAllocatedBytesForCurrentThread()` 的增量。

- 事件分发包含一个短回调。接收事件读取有效长度和首字节，发送事件读取正文字节数。另外三组对照加入第二个接收订阅者，分别读取连接 ID、远端地址快照或 UTF-8 字符串。订阅和取消订阅放在计时区间外。业务处理和网络耗时另计。
- 拆帧测量使用连续输入与每次送入 23 B 两种条件，均计入把样本数据复制到读缓冲区的成本。每个长度帧线上正好 64 B，23 B 输入会在不同的帧头和正文位置断开。
- 写入长度帧时复用目标缓冲区。文本项从现有字符串开始，包含计算 UTF-8 字节数和编码。接收端把正文解码为字符串的成本另见 `tcp-text`。
- `spsc-pair` 检查底层 SpscBuffers 的 long 队列，先连续写入 256 个值，再按顺序读回。它只能说明这个单线程批次的成本。完整发送队列还负责共享额度、串行提交、缓冲区所有权和每次请求的结果。

## 2. 同机原生对照

每台机器独立运行下面的命令。建议暂停其他构建、下载和压测，使用不同的 `--out` 文件保留多次运行的记录。使用相同的原生驱动，改变被测的发送端或接收端。服务在测试进程内运行，没有经过物理网卡。新建连接、启动、预热、关闭不计入速率。

```sh
dotnet benchmarks/VelaSockets.Benchmarks/bin/Release/net10.0/VelaSockets.Benchmarks.dll --control --match-send --rounds=12 --warmup=800 --ms=2200 --min-ratio=0.90 --out=artifacts/benchmarks/local.json
```

- `--control` 每轮运行三次。Socket 和 SocketRepeat **执行同一份原生代码**，VelaSockets 执行库。每六轮覆盖全部六种先后顺序，三组各在每个位置出现两次。当前版本跑两次这样的循环，合计 12 轮。每个场景用 24 次原生样本合并计算基线，与 12 次库样本比较。省略时每轮只运行一次原生和一次库，奇偶轮交换顺序。
- `--match-send` 让原生回显也尝试直接非阻塞写入，写不完转异步，UDP 复用目标地址。原生文本回显按已知帧长处理。原生持续发送和 8 路群发使用同步写入循环，确保写完。库可以在发送积压时合并多条 TCP 消息。各路径没有刻意补齐事件通知、队列或限额的额外成本。
- `--address=127.0.0.1` 是默认回环地址，也可用 `127.0.0.2` 或 `::1`。跨机请使用下文的 LanBench。
- `--read-size=16384` 调整两边的 TCP 读取块。原生连续接收默认不传取消令牌，加 `--native-cancel` 可对照观察令牌成本。所有 TCP 场景启用 NoDelay。
- `--cases=tcp64,tcp-rx,udp64` 只测选定的场景，默认全部。快速验证可使用 `--rounds=2 --warmup=200 --ms=500`，短测不用于性能结论。
- `--min-ratio=0.90` 是可选的诊断线。任一场景的库速率中位数除以合并后的原生速率中位数低于该值时，程序在完整保存数据后以退出码 2 结束。默认不设门槛。只看一个比例容易遗漏尾延迟、CPU 和分配量的代价。
- [Report.ps1](Report.ps1) 读取 `results` 中的 `windows` 和 `linux` 两套 `-managed.json`、`-net10.json`、`-stress.json`。在根目录执行 `pwsh -File benchmarks/Report.ps1` 重新校验顺序、次数、速率及关闭通知并生成报告。历史实验保存在 [initial](results/initial)，其中 Linux 是 WSL2，测试场景和发送路径与本轮不同，请勿混用。

为减少多连接测试对第一项回显的影响，本轮按多连接压力、应用层单项计时、同机原生对照的顺序执行。最早的 [16 项测量](results/initial/README.md)、[19 项诊断](results/before/README.md) 和 [preview.1 的 21 项复测](results/preview-1/README.md) 分别保留，未将历史样本混入当前结果。

[缩短轮换间隔的独立复测](STABILITY.md)用 36 轮检查常用场景和大幅偏离原生的场景。主测试完成后，执行 `pwsh -File benchmarks/Stability.ps1 -ListCases` 可以按同一规则列出复测项目。

### 每个场景的工作量

| 场景 | 原生基线与库的实际工作 |
| --- | --- |
| tcp64、tcp4096 | 同一个阻塞式原生客户端发送 64 / 4096 字节，再收足字节并逐字节比较。对端为原生异步收发循环或 `TcpServer.OnReceive` 加 `Reply(msg.Data)` |
| tcp8x64 | 同上，八个独立连接和八个驱动线程同时往返。统计总请求数 |
| tcp-frame | 64 字节包含四字节大端长度头。库解析、分发、重新加头。原生对照直接回传线上字节，没有解析费用 |
| tcp-text、udp-text | 64 字节，包含 16 个中文字符和 12 位序号。库用 `msg.Reply(msg.Text)`。原生也解码再编码 UTF-8，复用读缓冲发回。TCP 用四字节长度头，原生预知整帧长度并检查帧头。UDP 双方都获取目的地址 |
| tcp-fanout | 一次 `SendAll` 给 8 个 TCP 客户端各发 256 字节。原生逐个写入套接字。用相同驱动收齐并逐字节核对所有 8 份正文，延迟按整批计，速率按每份计 |
| tcp-burst | 驱动连续写 64 次，每次 256 字节，再收齐并核对 16 KiB。速率按每次写入计，往返分位数按整个窗口计。TCP 可以合并写入 |
| tcp-rx | 原生驱动每次写入 64 KiB。原生接收循环与库回调都检查收到分段的首尾字节并累计字节数 |
| tcp-tx、tcp-tx64 | 16 KiB / 64 字节连续发送。原生用同步 Socket.Send 并处理部分发送，库用 TcpClient.Send。接近队列上限时用 WaitForSendIdleAsync 等待，对端相同。最后一个字节抵达后才停止计时 |
| tcp-frame-tx、tcp-text-tx | 持续发送含有 4 B 长度头、60 B 正文的消息。前者是二进制，后者是中文文本。原生也拼接头和正文、编码文本。接收端按流偏移逐字节检查，涵盖合帧和拆包 |
| tcp-events | 64 字节连续发送，库订阅 OnSend 并累加正文长度。原生每次发送完成后也累加。总量必须与对端接收字节数一致 |
| udp64、udp1200 | 完整的 UDP 回显。两边都用 ReceiveMessageFromAsync 获取目的地址与接口信息。库为默认配置的 UdpNode |
| udp-fast | 纯单播节点关闭 ReceivePacketInformation，两边复用 SocketAddress。无需入组、区分目的地址或接口时可选 |
| udp-fixed | 原生连接式 UDP 与 UdpClient。两个响应端都绑定固定对端 |
| udp-session | UdpServer 按来源查找会话并回复，原生复用 SocketAddress 回显。测量在预热建立会话后开始 |
| udp-duplex、udp-tx | 每次定向发送 256 字节，八个报文为一个窗口，接收端按序号检查漏包与重复。前者双方均挂起接收，后者原生只发送且 UdpNode 设置 SendOnly。固定地址字符串重复发送复用目标快照 |

### 怎样阅读结果

- JSON 包含每轮实际秒数、操作数、字节数、进程 CPU 时间、分配量、各代 GC 次数和 P50 / P95 / P99。所有回显速率只计算请求方向一次。发送、接收持续吞吐场景没有往返分位数。
- 往返延迟在驱动侧用 Stopwatch 记录，从写入到收到完整回复，单位微秒。每个驱动保留最近 262,144 个样本。报告中的 P99 是每轮 P99 的中位数。
- 中文文本场景分配包含解码后的字符串。群发测量包含接收端逐份核对的时间。其余二进制回显只计到收到完整回复，随后再核对数据。
- CPU 和分配指标覆盖整个进程，包含对端、测量逻辑及 .NET 运行时。数据中的 0.0 B/op 表示按一位小数显示后接近零。使用目的地址信息时，原生接口也会产生端点对象。读取 `msg.Text`、主动复制数据等业务分配不在二进制回显测试中。
- UDP 允许乱序。主动发送场景检查每个到达的序号属于本窗口且只出现一次，记录到达顺序变化。丢失或重复会导致基准失败。回显场景每连接只保留一个未完成请求。该基准不测网络拥塞下的最大无丢包速率。
- 操作系统调度、CPU 频率、网卡卸载和虚拟网络都会影响结果。若个别轮超过 100%，请同时看相邻轮、CPU 和尾延迟。不要由一次回环结果推断真实局域网吞吐、断线检测时间或 HP-Socket 的表现。

## 3. 多连接与重启

```sh
dotnet benchmarks/VelaSockets.Benchmarks/bin/Release/net10.0/VelaSockets.Benchmarks.dll --stress --clients=1024 --seconds=20 --cycles=3 --out=artifacts/benchmarks/stress.json
```

[TcpAgent 与 TcpServer 压力测试](VelaSockets.Benchmarks/Stress.cs)使用长度前缀，每条连接只有一个 128 字节请求在途。每次回显都逐字节比对该设备的序号和正文，然后再发下一次。每轮都让所有连接完成最后一次往返，停止两端，复用相同的组件再次启动。检查每个连接恰好关闭一次、成功发送次数等于往返次数的两倍、连接数和积压归零。Windows 与 Linux 的原始记录另含进程句柄数、工作集和强制回收后的托管堆估计值。工作集会包含运行时缓存，不能单凭其增长断定内存泄漏。

默认在每条连接就绪时立即发出第一条消息。`--idle-start` 等所有连接都建立后再发送，`--trace-start` 每秒打印连接数、往返数和线程池积压。`--accepts=16` 控制同时等待接入的数量，`--backlog` 控制内核待接入队列。这两项用途不同。Linux 同一进程同时运行两端，1,024 个连接需要超过 2,048 个描述符。检查 `ulimit -Sn` 是否足够，本次仅在测试进程的子 Shell 中设为 4,096。

压力记录区分提交全部连接、Agent 就绪、服务端接入、所有连接都收到首个回复的耗时，并记录从各自请求开始到 OnConnect 的分位数。所有首个回复到达后另计稳定收发时间。总回复数还包括建连和停止前的最后一次回显。

## 4. 两机局域网互通

日常检查可直接运行[双机示例](../samples/TwoMachines/Program.cs)，命令见[根目录快速入门](../README.md)。需要与原生对照时运行 [LanBench](VelaSockets.LanBench/Program.cs)。两台机器分别运行下列一条命令。先把两端地址替换成实际网卡的 IPv4 单播地址。服务端打印 READY 和临时控制端口，客户端命令末尾用实际端口替换 45678。

```sh
dotnet run --project benchmarks/VelaSockets.LanBench -f net10.0 -c Release -- --server --bind=192.168.1.20 --peer=192.168.1.21 --rounds=6 --ms=1800 --warmup=420 --mib=4
dotnet run --project benchmarks/VelaSockets.LanBench -f net10.0 -c Release -- --client --host=192.168.1.20 --port=45678 --out=artifacts/benchmarks/lan-wifi.json
```

服务端在指定地址等候一台指定客户端，90 秒未连入就退出。各场景使用单独的临时数据端口，控制通道交换计划、端口和各阶段完成信号。只在受信任网络运行。IP 检查不提供认证或加密。SSH 用于部署和启动，计时流量直接在两台机器之间传输。

- 原生、仅服务端使用库、两端使用库，六轮覆盖所有顺序。每一轮重新连接、预热，再开始计时。单请求回显核对序号和完整正文，报告成功往返数与延迟分位数。库客户端的等待者唤醒包含在时间内。
- 服务端 UDP 使用 UdpNode，客户端使用固定目标 UdpClient。等待窗口为 300 毫秒，未匹配回复不计成功。超时无法区分请求丢失、回复丢失、延迟超限或调度停顿。
- 上传和下载以 16 KiB 块发送，预热 256 KiB，正式测量按 `--mib` 指定的容量。两个方向都逐字节比较。上传计时包含对端返回完成信号的时间。
- 复测时将服务端参数改为 `--cases=tcp-upload,tcp-download --rounds=12 --ms=500 --warmup=100 --mib=8`。重新启动客户端并保存为 `lan-bulk.json`。使用 `pwsh -File benchmarks/LanReport.ps1` 从现有两份正式记录生成 [WIFI.md](WIFI.md)。短时传输对网络、调度和 TCP 连接启动阶段很敏感，记录只用来展示实际波动。

## 优化依据

[修改前后实测](COMPARISON.md)涵盖小消息发送、固定对端 UDP 接收和多连接启动过程。运行 `pwsh -File benchmarks/Comparison.ps1` 可从独立的历史样本重新计算这些数字。

- 未配置单次发送超时、队列空闲时，原始流和定长二进制帧直接尝试非阻塞写入。文本和带头、带行尾的消息，线上长度在 1 到 512 字节时直接写进栈缓冲区。写不完只复制未发送的后缀，不必重新编码。较大消息或有积压时直接编码进借来的数组。只有发送重叠时才按需创建或扩展 SpscBuffers 队列。
- 固定对端的 UdpClient 使用单独的接收循环。回调直接使用已知的对端，无需每次处理地址、多播组和会话。零长度报文、超长报文和可恢复的异常仍然按原有契约处理。
- 读写相同队列时由库串行化多个生产者，只有一个发送者消费。限额同时覆盖本连接和组件总量。通过等待清空替代生产者持续轮询，慢客户端达到限额后不会无限分配。
- TCP 已有数据等待发送且没有单独的发送期限时，后续消息可以直接写进队尾缓冲区，每块最多合并 16 条、128 KiB。已排队的块随时可发送，无需等满。保留每条消息的请求号和正文长度，半途失败时按已知的完整消息边界报告成功、失败或取消。UDP 数据报始终独立。
- 默认原始 TCP 接收直接异步读取，保留取消、暂停和恢复能力。按行解析保留上次扫描位置，长行被逐字节拆开时无需反复扫描已有内容。
- 稳定连接集合可复用群发目标快照。文本群发先编码一次，避免按连接重复转码。发送完成事件延迟构造远端地址副本。重复发送到相同 UDP 地址可重用地址快照。只发送 UDP 时避免创建不需要的接收循环。
