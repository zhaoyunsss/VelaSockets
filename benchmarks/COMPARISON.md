# 哪些修改值得保留

这里只比较开发过程中的单项改动。[完整版本与原生的对照](RESULTS.md)使用独立的一组测量。[原始数据](results/experiments) · [报告脚本](Comparison.ps1)

每项依次启动旧版 A、新版 B、新版 B、旧版 A 四个进程，在每个进程里让库和原生交替先运行，共四轮。各版本每个场景有 8 个库样本和 8 个原生样本。表内列出旧版 / 新版各自的中位数。吞吐比用库的中位数除以同一版本的原生中位数，越高越好。CPU 比按整个进程每操作 CPU 时间计算，越低越好。这里 A、B 表示代码版本，和完整测试里的两次原生重复测量含义不同。

同时看绝对速率和比值。原生重复测量也在波动，短测中的变化方向未必能在另一台机器上重现。所有数据都来自本机回环、.NET 10 Release，使用相同的 --match-send 选项。

## 小消息发送

A 在发送带帧头的消息和文本时从 ArrayPool 租用数组。B 在队列空闲、未设发送超时且编码后线上长度为 1 到 512 字节时使用栈内存，立即尝试一次非阻塞写入。只有未写完的后缀需要租用数组。两组使用同一基准程序，库中仅改动 SendQueue。udp-fixed 走原有的二进制发送路径，可用来观察未改变的路径有多大波动。

### Windows 发送

Microsoft Windows 10.0.26300，每次预热 550 ms、计时 1200 ms。[A1](results/experiments/windows-a1.json) · [B1](results/experiments/windows-b1.json) · [B2](results/experiments/windows-b2.json) · [A2](results/experiments/windows-a2.json)

| 场景 | 原生 MiB/s | 库 MiB/s | 吞吐比 | 库 CPU ns/op | CPU 比 |
| --- | ---: | ---: | ---: | ---: | ---: |
| tcp-frame-tx | 4.64 / 2.17 | 4.18 / 2.18 | 90.08% / 100.54% | 42998 / 72716 | 106.27% / 100.63% |
| tcp-text-tx | 4.40 / 2.32 | 4.45 / 2.39 | 100.95% / 103.15% | 42462 / 69099 | 97.83% / 96.89% |
| udp-text | 1.17 / 0.95 | 1.05 / 1.13 | 89.40% / 119.11% | 111807 / 103923 | 108.21% / 85.85% |
| udp-fixed | 1.36 / 1.11 | 1.34 / 1.04 | 98.57% / 94.13% | 95444 / 108432 | 98.33% / 101.53% |

### Ubuntu 发送

Ubuntu 24.04.4 LTS，每次预热 550 ms、计时 1200 ms。[A1](results/experiments/linux-a1.json) · [B1](results/experiments/linux-b1.json) · [B2](results/experiments/linux-b2.json) · [A2](results/experiments/linux-a2.json)

| 场景 | 原生 MiB/s | 库 MiB/s | 吞吐比 | 库 CPU ns/op | CPU 比 |
| --- | ---: | ---: | ---: | ---: | ---: |
| tcp-frame-tx | 22.90 / 23.40 | 21.13 / 23.86 | 92.27% / 101.98% | 14467 / 13395 | 103.79% / 96.36% |
| tcp-text-tx | 23.08 / 22.88 | 20.83 / 22.11 | 90.28% / 96.64% | 15024 / 14500 | 108.93% / 101.79% |
| udp-text | 3.99 / 4.10 | 3.92 / 3.98 | 98.32% / 96.89% | 44261 / 43534 | 103.51% / 103.02% |
| udp-fixed | 4.98 / 4.65 | 4.36 / 4.18 | 87.45% / 89.92% | 40170 / 41560 | 114.48% / 111.01% |

## 固定对端 UDP 接收

两组都已启用小消息发送改动。A 的 UdpClient 走通用接收循环，B 为固定对端单独调用 ReceiveAsync，复用已知的对端，也不用检查多播组和会话。udp-fast 仍走通用的无目的地址信息路径。B 当时还有一项只涉及 TcpServer 的试验，这两项 UDP 测试均不创建 TcpServer。

### Ubuntu 接收

Ubuntu 24.04.4 LTS，每次预热 600 ms、计时 1400 ms。[A1](results/experiments/receive-a1.json) · [B1](results/experiments/receive-b1.json) · [B2](results/experiments/receive-b2.json) · [A2](results/experiments/receive-a2.json)

| 场景 | 原生 MiB/s | 库 MiB/s | 吞吐比 | 库 CPU ns/op | CPU 比 |
| --- | ---: | ---: | ---: | ---: | ---: |
| udp-fast | 4.16 / 4.09 | 4.18 / 4.24 | 100.44% / 103.67% | 43642 / 41901 | 100.09% / 98.95% |
| udp-fixed | 4.86 / 5.13 | 4.31 / 4.92 | 88.61% / 95.86% | 40857 / 35619 | 111.69% / 104.92% |

## Windows 同时建立 1,024 条连接

每轮每条连接都要完成第一次回显，再连续运行 3 秒，核对所有消息和关闭次数。下表列出每一轮，时间从提交第一条请求起算。每条连接的最大值从本次连接请求开始算，不含排在它前面的其他连接。

| 版本 | 何时开始收发 | 并行接入数 | 轮次 | 提交完 s | Agent 就绪 s | 全部首回 s | 单连接 P99 / 最大值 ms |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| [原版](results/experiments/start-16-before.json) | 各自就绪时 | 16 | 1 | 0.743 | 0.763 | 1.034 | 18.39 / 26.64 |
| [原版](results/experiments/start-16-before.json) | 各自就绪时 | 16 | 2 | 3.315 | 3.356 | 3.608 | 48.87 / 60.64 |
| [提前等待下次接入](results/experiments/start-16-new.json) | 各自就绪时 | 16 | 1 | 2.867 | 2.926 | 3.016 | 72.56 / 88.77 |
| [提前等待下次接入](results/experiments/start-16-new.json) | 各自就绪时 | 16 | 2 | 2.208 | 2.300 | 2.447 | 82.36 / 107.86 |
| [提前等待下次接入](results/experiments/start-32-new.json) | 各自就绪时 | 32 | 1 | 0.803 | 0.819 | 0.840 | 27.92 / 50.41 |
| [提前等待下次接入](results/experiments/start-32-new.json) | 各自就绪时 | 32 | 2 | 6.430 | 6.519 | 6.792 | 148.40 / 198.02 |
| [提前等待下次接入](results/experiments/start-idle-new.json) | 等全部连接就绪 | 16 | 1 | 0.466 | 0.466 | 0.594 | 2.30 / 9.30 |
| [提前等待下次接入](results/experiments/start-idle-new.json) | 等全部连接就绪 | 16 | 2 | 0.448 | 0.448 | 0.573 | 0.67 / 3.81 |
| [保留版](results/experiments/start-ready.json) | 等全部连接就绪 | 16 | 1 | 0.250 | 0.250 | 0.364 | 3.74 / 13.18 |
| [保留版](results/experiments/start-ready.json) | 等全部连接就绪 | 16 | 2 | 0.330 | 0.330 | 0.561 | 0.48 / 2.95 |
| [保留版](results/experiments/start-ready.json) | 等全部连接就绪 | 16 | 3 | 0.338 | 0.338 | 0.553 | 0.54 / 2.99 |

提前等待下次接入、把接入并发提高到 32 都没有表现出稳定优势。保留原来的接入流程，默认并发为 16。提交连接时同时高频收发会让发起连接的循环也变慢。若设备可接受先连接再开始业务，可以等连接就绪后统一启动。完整测试仍使用更繁忙的逐个就绪即发送方式。
