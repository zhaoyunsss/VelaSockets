# 初始测量数据

首次对照在同一台电脑上的 Windows 和 Ubuntu WSL2 内分别运行。每边 16 个场景，每场景 6 轮，每轮测一次原生 Socket 和一次 VelaSockets。预热 600 ms、计时 1,800 ms。这一轮没有重复的原生对照。压力测试使用 256 条连接，每轮 20 秒，共 5 轮。

| 环境 | 原生与库的 192 个样本 | 多连接与重启 |
| --- | --- | --- |
| Windows | [同机测试](windows-net10.json) | [压力测试](windows-stress.json) |
| Ubuntu WSL2 | [同机测试](linux-net10.json) | [压力测试](linux-stress.json) |

后续测试增加了多连接并行接入、合并排队写入、固定对端 UDP 接收等改动，调整了原生发送路径，并使用单独的 Ubuntu 实体机。评估当前版本请查看[最新数据和测试条件](../../RESULTS.md)。
