# Socket 异常与跨平台验收清单

[返回功能设计](DESIGN.md) · [绑定](#bind) · [连接与消息](#tcp) · [UDP](#udp) · [停机](#stop) · [TCP 保活](#keepalive) · [三平台验收](#matrix)

**要解决的首要问题是开发者能否在正确的位置处理失败。** 端口冲突由启动调用抛出原始 `SocketException`。运行中才暴露的故障走事件，不能从已经返回的启动调用再抛回。完整规则与示例见[端口占用与异常](DESIGN.md#errors)。

截至 2026-12-29，选取 7 个仓库的 48 条相关 issue，含 14 条开放、34 条已关闭，其中 25 条来自 .NET Runtime。表内状态取自查询时的 GitHub 记录，链接可查看原始讨论。**关闭可能表示修复、重复、长期无活动或无法复现。** 即使仍开放，也不能据此认定当前目标版本必然有问题。多条记录可能指向同一现象。

下文把原始记录和本库验收目标分列。第一节与第六节记录原生 Socket 实验，预览版的自动化验证范围见[第七节](#matrix)。

## 1. 先看端口占用的真实结果

Windows 版本 10.0.26300，PowerShell 所在运行时为 .NET 11.0.0。仅绑定 IPv4 回环地址 `127.0.0.1`。每组先让第一个 Socket 绑定端口 0，查询实际分配的端口，保持它打开，再用第二个 Socket 请求相同地址和端口。TCP 在绑定后开始监听。8 种组合各重复 3 次，三轮一致。未发送网络数据。

| 第一个 → 第二个 | 两端选项 | 第二个 Socket 的结果 |
| --- | --- | --- |
| TCP → TCP，UDP → UDP | 双方使用运行时默认值 | Bind 抛 `AddressAlreadyInUse`（10048） |
| TCP → TCP，UDP → UDP | 双方显式独占 | Bind 抛 `AddressAlreadyInUse`（10048） |
| TCP → TCP，UDP → UDP | 第一个独占，第二个请求复用 | Bind 抛 `AccessDenied`（10013） |
| TCP → UDP | 双方独占，数字端口相同 | 绑定成功 |
| UDP → UDP | 双方显式允许地址复用 | 绑定成功。未验证谁能收到数据 |

**应用只对自己能处理的错误做决定。** `AddressAlreadyInUse` 可提示冲突。`AccessDenied` 可能来自权限或独占规则，不能断言其他程序占用了端口。`AddressNotAvailable` 要核对本地地址和网卡。端口查询只是诊断信息，不能替代真实绑定。参考 [Socket.Bind](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.bind?view=net-10.0)、[SocketError](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socketerror?view=net-10.0)、[Winsock 复用矩阵](https://learn.microsoft.com/en-us/windows/win32/winsock/using-so-reuseaddr-and-so-exclusiveaddruse) 和 [Linux bind(2)](https://man7.org/linux/man-pages/man2/bind.2.html)。

<a id="bind"></a>

## 2. 绑定、重启与复用

| 来源 | 状态 | 公开记录及讨论结论 | 本库应怎样验证 |
| --- | --- | --- | --- |
| [HP-Socket #272](https://github.com/ldcsaa/HP-Socket/issues/272) | 已关闭 | Windows 启动偶发返回 false，报告者改动网卡后症状消失，根因未定 | 同时开启多网卡和虚拟网卡，指定其中一个已失效的 IP。异常能定位操作和地址，不猜为端口占用。 |
| [.NET Runtime #136672](https://github.com/dotnet/runtime/issues/136672) | 开放 | 有 Windows 更新后枚举监听端口漏掉通配监听的报告，仍在跟踪 | 两个进程同时争用同一 TCP 端点，不能靠启动前的端口清单判定成功。赢家正常监听，失败方抛异常。 |
| [.NET Runtime #36618](https://github.com/dotnet/runtime/issues/36618) | 已关闭 | UDP 重复绑定未报错，讨论涉及平台默认值。因不活跃关闭 | 普通接收端和显式复用端分开测，记录实际绑定与实际投递。不得为消除启动错误静默开启复用。 |
| [.NET Runtime #100043](https://github.com/dotnet/runtime/issues/100043) | 已关闭 | 提交者发现构造 UdpClient 时已占用端口，随后又显式绑定 | 仅构造本库组件不占端口。只启动一次才占用，重复 Start 明确报状态错误。 |
| [.NET Runtime #49655](https://github.com/dotnet/runtime/issues/49655) | 已关闭 | macOS 上显式 IPv4、双栈与通配绑定的结果出现差异 | 把具体 IP、0.0.0.0、IPv6 的 ::、仅 IPv6 和双栈交叉组合，交换启动顺序。禁止只按端口号判重。 |
| [.NET Runtime #23803](https://github.com/dotnet/runtime/issues/23803) | 已关闭 | 旧版 Unix 运行时释放后立即重绑失败，报告者确认升级后改善 | 建立过 TCP 连接再停止，等待停止完成后尝试原端口。区分本库残留和系统拒绝，禁止强行重绑。 |
| [.NET Runtime #73920](https://github.com/dotnet/runtime/issues/73920) | 开放 | 标题提到 Linux 端口复用，示例实际调用了 ReuseUnicastPort | 区分客户端临时端口复用和同端口监听分流。明确请求的平台能力不可用时报告失败。 |
| [HP-Socket #318](https://github.com/ldcsaa/HP-Socket/issues/318) | 开放 | 用户反馈双栈设置时机过晚，评论指出 6.0.7 已增加 SetDualStack | 在启动前明确地址族。指定双栈时用 IPv4、IPv6 两个客户端分别连通验证。 |
| [.NET Runtime #122435](https://github.com/dotnet/runtime/issues/122435) | 已关闭 | 禁用 IPv6 的环境中通配监听出现回归 | 仅 IPv4 环境的 IPv4 监听应成功。强制要求双栈时明确失败，不悄悄退回单栈。 |
| [HP-Socket #257](https://github.com/ldcsaa/HP-Socket/issues/257) | 开放 | 固定广播或多播目标与本地端口耦合，同机运行出现冲突 | 只发送的 UdpCast 默认使用系统分配的源端口。显式指定冲突的 BindPort 必须抛出。 |
| [HPSocket.Net #11](https://github.com/int2e/HPSocket.Net/issues/11) | 已关闭 | UDP 固定本地端口连接失败，维护者回复已修复 | 分别用本地端口 0 和指定端口连接。查询本地实际端点，并在另一端确认报文来源。 |
| [SimpleUdp #22](https://github.com/jchristn/SimpleUdp/issues/22) | 已关闭 | 旧版本收发源端口不同，维护者说明 3.0.0 已调整 | 两个直连节点用固定端口互发，不经过地址转换时，按收到的来源回复应回到原节点。 |

**平台约束。** [.NET 10.0.16 的 Unix 代码](https://github.com/dotnet/runtime/blob/v10.0.16/src/native/libs/System.Native/pal_networking.c#L2420-L2458) 在具备相应选项时会联动设置地址和端口复用。不能把托管属性名理解为跨平台完全一致的行为。Linux 的 [SO_REUSEPORT](https://man7.org/linux/man-pages/man7/socket.7.html) 对绑定顺序和有效用户身份有要求。Windows 的 [SO_REUSE_UNICASTPORT](https://learn.microsoft.com/en-us/windows/win32/winsock/sol-socket-socket-options) 面向临时端口复用。[Apple 的重复绑定规则](https://developer.apple.com/library/archive/documentation/System/Conceptual/ManPages_iPhoneOS/man2/setsockopt.2.html) 也不能直接当作 Linux 的分流承诺。

<a id="tcp"></a>

## 3. 连接状态、消息顺序与发送结果

| 来源 | 状态 | 公开记录及讨论结论 | 本库应怎样验证 |
| --- | --- | --- | --- |
| [HP-Socket #321](https://github.com/ldcsaa/HP-Socket/issues/321) | 开放 | 异步建连超时难控制，维护者建议当时由应用管理 | Agent 给每个目标独立的连接期限。一个目标超时应带回其 ID，不能取消其他目标。 |
| [.NET Runtime #138036](https://github.com/dotnet/runtime/issues/138036) | 开放 | Windows 上本机拒绝连接的耗时可能随候选地址数量增加 | 同一主机名返回多地址时使用一次连接总期限。区分立即拒绝、超时和主动取消。 |
| [HPSocket.Net #26](https://github.com/int2e/HPSocket.Net/issues/26) | 已关闭 | 异步 Connect 返回后，用户把状态理解为已连通 | 连接申请受理后仍在连接中，真正连通才通知 OnConnect。测试失败与成功两条路径。 |
| [HPSocket.Net #14](https://github.com/int2e/HPSocket.Net/issues/14) | 已关闭 | 连接失败时 Windows 与 CentOS 上 OnClose 表现不同 | 调用即失败直接抛出。Agent 受理后失败带 ID 通知 OnError，未建立连接不产生虚假的关闭事件。 |
| [.NET Runtime #139926](https://github.com/dotnet/runtime/issues/139926) | 开放 | 报告 Linux 接受的新连接实际超时与属性读值不一致 | 分别检查监听、已接入连接的超时行为和实际经过时间。不能只验证回读的配置。 |
| [SuperSimpleTcp #181](https://github.com/jchristn/SuperSimpleTcp/issues/181) | 已关闭 | KeepAlive 时间单位混用，维护者称已合并修正 | 若开放保活配置，客户端和服务端统一使用时长类型，测实际间隔。保活不能代替业务应答。 |
| [SuperSimpleTcp #236](https://github.com/jchristn/SuperSimpleTcp/issues/236) | 已关闭 | 并发回调可能打乱片段处理顺序，维护者已调整处理方式 | 同一连接的首个回调故意延迟，第二个回调不能抢先完成。不同连接可以继续。 |
| [SuperSimpleTcp #228](https://github.com/jchristn/SuperSimpleTcp/issues/228) | 已关闭 | 短连接先收到断开通知，最后的数据未交付。维护者称已发布修正 | 对端完整发送一条消息后正常关闭，不等回复。必须先交付消息再通知关闭。 |
| [TouchSocket #119](https://github.com/RRQM/TouchSocket/issues/119) | 已关闭 | 短连接有建立和断开事件却没有收到数据，维护者回复已修复 | 短连接连续发送多帧后关闭，核对首帧、末帧、顺序与关闭事件次数。 |
| [HP-Socket #327](https://github.com/ldcsaa/HP-Socket/issues/327) | 开放 | 用户怀疑半帧跨重连残留，维护者指出已有重置逻辑，未证实缺陷 | 收到半个长度头或半段正文后断开，下一条连接的第一帧必须独立解析。 |
| [SuperSimpleTcp #183](https://github.com/jchristn/SuperSimpleTcp/issues/183) | 已关闭 | 客户端在线却不读数据，报告者观察到发送任务持续积压 | 一个接收端停止读取，其他设备继续通信。限额达到后拒绝新增发送，并能查询被拒目标。 |
| [HPSocket.Net #37](https://github.com/int2e/HPSocket.Net/issues/37) | 已关闭 | 发送事件不触发，维护者指出 6.0.3 已修正 | 发送已受理的每项只产生一个终态。验证短发、并发、关闭和取消，不能拿本机完成当远端收到。 |
| [HP-Socket #323](https://github.com/ldcsaa/HP-Socket/issues/323) | 开放 | 用户报告发送看似滞后一包，维护者提示检查回调阻塞，原因未定 | 分别测试回调立即返回、慢回调和空闲后只发一条。无后续发送也要得到完成或失败结果。 |

**容易混淆的信号。** [Socket.Connected](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.connected?view=net-10.0) 给出最近已知状态。[SendAsync](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.sendasync?view=net-10.0) 返回本次发送的字节数。收到 TCP 的 FIN 说明对端结束了发送方向，仍可能等本地回信。接收容量大于零且已读尽此前数据时，[读取返回 0](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.receiveasync?view=net-10.0) 才可按正常读结束处理。另见 [RFC 9293 半关闭](https://www.rfc-editor.org/rfc/rfc9293.html#section-3.6.1)。

<a id="udp"></a>

## 4. UDP、网卡、广播和多播

| 来源 | 状态 | 公开记录及讨论结论 | 本库应怎样验证 |
| --- | --- | --- | --- |
| [.NET Runtime #83525](https://github.com/dotnet/runtime/issues/83525) | 已关闭 | 在指定本机 IP 上监听时，Windows 和 Linux 的 UDP 广播接收差异 | 分别绑定通配地址和具体网卡，实测单播及子网广播。收到单播不能证明能收到广播。 |
| [.NET Runtime #118654](https://github.com/dotnet/runtime/issues/118654) | 已关闭 | macOS 26 测试版选择默认多播接口失败，讨论中修正限定于 .NET 10 | 默认网卡和显式选网卡都要验证。切换网卡后重新入组，检查实际目的组与入口索引。 |
| [.NET Runtime #134118](https://github.com/dotnet/runtime/issues/134118) | 已关闭 | 报告者最初怀疑 AOT，后在原生程序中也复现，具体机制未定 | macOS 上以同一发布产物分别验证回环、局域网和带作用域的 IPv6 链路本地地址。排查应用权限与网卡。 |
| [.NET Runtime #27739](https://github.com/dotnet/runtime/issues/27739) | 已关闭 | Windows UDP 接收出现 10054，讨论指向操作系统的错误反馈 | 向一个未监听目标发送后，由另一个有效目标发包。若系统报告不可达，不能把下一包来源误判为断线设备。 |
| [.NET Runtime #96237](https://github.com/dotnet/runtime/issues/96237) | 已关闭 | Linux 与 Windows 接收超时后，地址对象的状态不同 | 超时后接收另一来源，确认地址、端口和数据均正确。超时不能沿用上一次的来源。 |
| [.NET Runtime #97965](https://github.com/dotnet/runtime/issues/97965) | 已关闭 | 不同远端复用发送参数时目标出错，维护者标明已修复于 .NET 8.0.7 和 9.0 主线 | 交替向 A、B 两个目标发送不同编号，验证每条消息只送到正确目标。 |
| [.NET Runtime #138334](https://github.com/dotnet/runtime/issues/138334) | 开放 | 同一 UDP Socket 并发异步发送时有地址被清空和异常的报告 | 并发向多个目标发送，检查目标无串用、没有未处理异常，每个受理请求都有对应结果。 |
| [SimpleUdp #20](https://github.com/jchristn/SimpleUdp/issues/20) | 已关闭 | 高频接收可能覆盖旧数据，维护者称修正已发布至 1.2.2 | 首个订阅者放慢处理，后续包持续到达。当前通知结束前数据保持不变，第二个订阅者看到相同正文。 |
| [SimpleUdp #24](https://github.com/jchristn/SimpleUdp/issues/24) | 已关闭 | Windows 上两个固定端口进程交换启动顺序后接收失效，维护者随后发布新版本 | 先启动任意一端，在对端上线前发送。对端上线后的新数据必须能够双向收发，不要求补发早先丢失的包。 |

**相同现象可能有不同解释。** UDP 空数据报是有效消息。超长报文在 Windows 可能返回 `MessageSize`，Linux 可能截断。错误也可能由之前的发送引起，来源无法确定时必须留空。参见 [Winsock recvfrom](https://learn.microsoft.com/en-us/windows/win32/api/winsock2/nf-winsock2-recvfrom) 和 [Linux udp(7)](https://man7.org/linux/man-pages/man7/udp.7.html)。

Linux 上 [IP_MULTICAST_ALL](https://www.man7.org/linux/man-pages/man2/ip_multicast_all.2const.html) 会影响通配绑定的多播投递。多个组可有相同来源，要用目的地址与入口网卡区分，必要的信息缺失时不能猜组。参见 [.NET 数据报元信息](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.receivemessagefromasync?view=net-10.0)。IPv4 多播回环应分别改变收发端设置，见 [Winsock 多播选项](https://learn.microsoft.com/en-us/windows/win32/winsock/ipproto-ip-socket-options)。macOS 发布应用要单独验证 [Apple 本地网络隐私](https://developer.apple.com/documentation/technotes/tn3179-understanding-local-network-privacy)。

<a id="stop"></a>

## 5. 停机、退订与重连

| 来源 | 状态 | 公开记录及讨论结论 | 本库应怎样验证 |
| --- | --- | --- | --- |
| [.NET Runtime #138140](https://github.com/dotnet/runtime/issues/138140) | 开放 | Windows 正在接入客户端时关闭监听，有连接滞留的报告 | 启动与停止交错，客户端不能无限等待被遗弃的连接。停机完成后，旧实例不能再交付新连接。 |
| [.NET Runtime #137760](https://github.com/dotnet/runtime/issues/137760) | 开放 | Unix 收发与释放并发时，可能出现不同的异常类型 | 已知本地主动停止引发的取消不报成网络故障。运行状态下的意外释放仍须诊断。 |
| [.NET Runtime #47342](https://github.com/dotnet/runtime/issues/47342) | 已关闭 | macOS 阻塞收包与 Dispose 同时发生时挂起，按重复问题关闭 | 在无数据、突发来包、退组后分别请求停止，设置测试等待上限。 |
| [.NET Runtime #64551](https://github.com/dotnet/runtime/issues/64551) | 开放 | macOS 等待 UDP 数据时关闭可能卡住，上条所指的主问题 | 零流量时同样能停止，不需要用户额外发唤醒包。停止后可再次启动。 |
| [.NET Runtime #47425](https://github.com/dotnet/runtime/issues/47425) | 已关闭 | 未连接 UDP 的 Shutdown 跨系统结果不同，因不活跃关闭 | 普通 UDP 无需对端配合即可结束。反复停止或释放不产生虚假断线故障。 |
| [HPSocket.Net #32](https://github.com/int2e/HPSocket.Net/issues/32) | 已关闭 | UDP Dispose 不返回，维护者未能在示例中复现 | 覆盖初始化前释放、收发后释放、回调内发起 Stop 和重复停止，检查退出能完成。 |
| [HPSocket.Net #43](https://github.com/int2e/HPSocket.Net/issues/43) | 已关闭 | 报告接收回调异常导致程序退出，退订竞争仅是猜测 | 回调中撤销自身订阅、替换处理器或抛出异常。事件不得递归报错，不影响其他连接。 |
| [TouchSocket #2](https://github.com/RRQM/TouchSocket/issues/2) | 已关闭 | 断开事件中立刻重连失败，维护者确认过二次连接问题 | 约定允许重连的时间点，测试关闭时申请重连。新 ID 与旧回调隔离。 |
| [DotNetty #245](https://github.com/Azure/DotNetty/issues/245) | 开放 | 社区讨论断线后如何重连和复用对象 | 首版只提供手动重连。重复连接断开多轮，确认订阅没有重复、任何旧关闭通知都不能关闭新连接。 |

<a id="keepalive"></a>

## 6. TCP 保活与业务静默

| 来源 | 状态 | 公开记录及讨论结论 | 本库应怎样验证 |
| --- | --- | --- | --- |
| [.NET Runtime #24041](https://github.com/dotnet/runtime/issues/24041) | 已关闭 | 跨平台设置空闲时间、间隔与探测次数的 API 需求 | 分别设置三项并回读。不能仅看到 KeepAlive 开关为真就判定细项已生效。 |
| [.NET Runtime #27759](https://github.com/dotnet/runtime/issues/27759) | 已关闭 | 旧 Windows 控制接口使用毫秒，跨平台 TCP 属性按秒讨论 | 对时间使用 TimeSpan，核对 30 秒与 5 秒不会误成毫秒，非整秒配置明确拒绝。 |
| [.NET Runtime #46728](https://github.com/dotnet/runtime/issues/46728) | 已关闭 | macOS 上监听与接入配置差异，讨论建议对接入的连接单独设置 | 接入两台设备后逐一核对保活状态。仅查询监听端不能代表连入的设备。 |
| [.NET Runtime #42679](https://github.com/dotnet/runtime/issues/42679) | 已关闭 | 报告 macOS 设置成功却未观察到探测，Linux 设置失败。讨论提及单位和复现条件，未确定统一根因 | 查询实际值之外，还应在安静的受控网络上观察空闲探测。从探测出现到失联通知分别计时。 |
| [SuperSimpleTcp #153](https://github.com/jchristn/SuperSimpleTcp/issues/153) | 已关闭 | 旧 Windows 版本上探测次数设置失败，讨论指出支持程度与系统版本有关 | 仅开保活和显式指定三项分别验收。不支持自定义次数时必须指出具体选项，不能把用户要求的配置静默丢掉。 |

**本机验证范围。** Windows 10.0.26300，.NET 11.0.0，原生 Socket。回环地址 `127.0.0.1`、`::1` 各新建两次连接。主动连接端的初始读数为关闭，空闲 7,200 秒、间隔 1 秒、次数 10。仅在已接入的服务端连接打开保活并设置 30 秒、5 秒、3 次，客户端仍是初始值。随后在主动端也设置相同参数，两端均能读回。两种地址族另各建一条连接，只在服务端启用该配置，双方应用静默 50 秒后均无可读业务字节，随后发送 1 字节成功，接收内容正确。

**上述结果只确认了选项和健康空闲连接。** 没有抓取探测包，也没有模拟断电，不能据此承诺 45 秒判离线。以下项目在 Windows、Linux、macOS 上分别验收。

| 要区分的场景 | 观察结果 |
| --- | --- |
| 正常空闲 | 超过估算失联时间，连接仍能通信。观察到的内核探测不会触发业务回调，也不应刷新业务接收时间 |
| 空闲时突然失联 | 在受控环境里让链路无响应，避免用正常关闭代替断网。记录最后一次 TCP 活动、各次探测、实际系统错误和关闭时间。只关闭失联连接一次 |
| 业务程序无响应 | 设备停止处理命令，但系统仍可应答 TCP 探测。业务应答超时可独立发生，不将保活应答计作指令成功 |
| 已有数据等待确认 | 发送中断网，核对未完成发送的失败结果。此时可能采用 TCP 重传计时，不能用空闲保活公式判断超时 |
| 重连、接入与不支持的选项 | 每条新连接与重新连接都核对实际值。单条接入失败要报告具体选项，不能影响已接入的设备。主动停止不误报保活超时 |

[.NET TCP 选项](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socketoptionname?view=net-10.0)的空闲时间和间隔均以秒计。[Winsock](https://learn.microsoft.com/en-us/windows/win32/winsock/ipproto-tcp-socket-options) 的原生次数选项从 Windows 10 1703 起提供，空闲时间和间隔选项从 1709 起提供。运行时可能提供兼容处理，仍需核对实际组合。Linux 另有 [TCP_USER_TIMEOUT](https://man7.org/linux/man-pages/man7/tcp.7.html) 等影响断线时机的选项。macOS 可对照 [Apple TCP 头文件](https://github.com/apple-oss-distributions/xnu/blob/main/bsd/netinet/tcp.h#L229-L244) 和 [.NET Unix 映射](https://github.com/dotnet/runtime/blob/v10.0.16/src/native/libs/System.Native/pal_networking.c#L2159-L2181)。

<a id="matrix"></a>

## 7. 三个平台各自要过哪些关

**预览版已有的证据**来自[真实套接字测试](tests/SpscSockets.Tests)、[压力测试](benchmarks/README.md)和[两机互通](benchmarks/WIFI.md)。其余场景继续作为后续版本的验收条件。

| 环境 | 已检查 | 限制 |
| --- | --- | --- |
| Windows x64，.NET 8 / 10 | IPv4 和 IPv6、双栈、端口冲突和重试、保活回读、TCP 拆分及合并、慢端限流、发送与关闭顺序、UDP 空包与 60,000 字节大包、多播分组和退组 | 本机发往 127.0.0.1 网卡的多播用 TTL 0 验证，TTL 1 的原生对照未收到。定向广播只验证本地发送完成 |
| Ubuntu 24.04 WSL2 x64，.NET 10 | Windows 构建的程序集与 Ubuntu SDK 从源码独立构建的程序集都执行了回环验证，含定向广播接收、IPv4 和 IPv6 的 60,000 字节大包与整包拒收。多个源端口实测 TCP、UDP 的两个监听器均获得流量，UDP 相同来源的连续报文交给同一个监听者 | 本机 WSL2 内核 6.18.58.1 下，原生 UDP 在 `127.0.0.1` 收到 1,472 字节，1,473、4,096、60,000 和 65,507 字节均未收到。原生两端都绑定 `127.0.0.2` 或 `::1` 能完整收到这四种长度。Linux 大包用例用这两个地址执行，其余 IPv4 回环用例保留 `127.0.0.1` |
| Ubuntu 24.04.4 实体机 x64，内核 6.8.0-111-generic | 自包含测试程序与 SDK 10.0.405 的源码构建均在 .NET 10.0.16 验证。另在隔离的 .NET 8.0.34 运行时通过 103 项测试。与 Windows 用不同网卡地址做了 TCP、UDP 单播和双向传输，见[离线包与双机验收](benchmarks/INTEROP.md) | Windows 端经 Wi-Fi 访问。两次原生短传输本身即可有大幅波动。链路数据只能说明这次互通的结果，不能代替同机性能对照。实体机未验证跨物理网络的多播、广播或拔线保活失联 |
| macOS | 提供同一套跨平台测试 | 本次无可用 macOS 主机。未验证组播回环、套接字选项、权限或端口复用行为 |

**Linux 地址复用的特殊情况。** [.NET 的 Unix PAL](https://github.com/dotnet/runtime/blob/v10.0.16/src/native/libs/System.Native/pal_networking.c#L2408-L2449) 会一起设置 `SO_REUSEADDR` 和 `SO_REUSEPORT`。Linux 预览版通过 [SetRawSocketOption](https://learn.microsoft.com/en-us/dotnet/api/system.net.sockets.socket.setrawsocketoption?view=net-10.0) 分开设置并回读这两个选项。运行时还会在 [TCP 绑定前启用 SO_REUSEADDR](https://github.com/dotnet/runtime/blob/v10.0.16/src/native/libs/System.Native/pal_networking.c#L1767-L1779)。仅 Bind 尚未 Listen 的 TCP 端点在 Linux 可能不构成排他占用。冲突测试使用真实监听端，按操作系统实际结果报告错误。参见 [Linux socket(7)](https://man7.org/linux/man-pages/man7/socket.7.html)。

**Linux 多播隔离。** [IP_MULTICAST_ALL](https://www.man7.org/linux/man-pages/man2/IP_MULTICAST_ALL.2const.html) 的默认策略可能让未入组的套接字收到其他接收端订阅的多播。[IPv6 存在对应选项](https://lkml.iu.edu/hypermail/linux/kernel/1809.1/00593.html)。本机复现时，一个共享端口的 `UdpServer` 和一个禁用目的地址信息的 `UdpNode` 都收到了他组报文。现在在 Linux 接收端绑定前关闭对应地址族的全局投递，双栈分别设置两个选项。[回归用例](tests/SpscSockets.Tests/PlatformTests.cs)校验同端口的入组端能收，未入组端只收到后续单播。内核无法设置时保留 `SocketException` 并在其 `Data["SocketOption"]` 记录失败项。

**后续验收**需要补齐 macOS 并继续检验平台差异。每次记录系统构建号、运行时版本、架构、协议、地址族、绑定地址、网卡、是否复用、事件先后与原生错误码。涉及多播、广播和断网时，回环之外还需真实局域网。

| 场景 | 共同验收标准 | 特别检查 |
| --- | --- | --- |
| 端口占用与恢复 | 同协议同地址独占冲突，在调用点抛出。释放占用后允许再次启动。故意让绑定后入组失败，确认没有遗留端口 | Windows 10013 与 10048 分开记录。Linux 与 macOS 分别验证通配、具体地址和双栈组合 |
| 共享端口 | 检验每一端的实际收包对象和数量。两端都能绑定只通过了第一步 | Linux 单独验证分流模式，多组同端口不得串组。Windows、macOS 请求 Linux 专项能力时应明确拒绝 |
| 连接失败 | 远端拒绝、连接超时、主机名无效、用户取消分别可识别。每次连接结果唯一，迟到的结果不能覆盖取消后的新状态 | 主机名同时有 IPv4、IPv6，第一地址不可达，或系统禁用 IPv6 |
| TCP 边界 | 同一批消息整块、逐字节、跨中文字符送达时，分帧结果相同。完整帧后紧跟半帧再关闭时，先交付完整帧，再报错并关闭一次 | 分别模拟 FIN、RST、短连接和对端长期不读。半关闭后验证最后一条请求的回复 |
| UDP 边界 | 按 0、上限、上限加 1、远超上限、正常包的次序发送。不能交付截断内容，后续可继续接收 | Windows 验证不可达反馈，Linux 验证截断，macOS 验证无数据时退出 |
| 多网卡 | 组 A、B 共用一个端口，两个接口分别入组，退出 A 后 B 可用。断开网卡后，操作可失败但不能虚报仍在正确接口收包 | 明确指定接口、系统默认接口、IPv6 作用域与回环选项分别测试。macOS 分开发运行和实际发布应用 |
| 停机与回调 | 无连接、正在接入、正在接收、发送积压、回调内请求停止五种状态分别测试。等待停止完成后无旧事件 | 记录停止用时并设置测试超时。运行时自身问题无法排除时保留复现记录，不把跳过标成通过 |

跨平台构建能判定的能力提前拒绝。权限、当前接口、网卡切换及端口竞争只在运行时可知。没有可用的第二接口、禁用 IPv6 或网络策略禁止多播时，标明未验证的具体条件。
