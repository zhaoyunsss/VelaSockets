[CmdletBinding()]
param(
    [string]$Results = (Join-Path $PSScriptRoot 'results/experiments'),
    [string]$Output = (Join-Path $PSScriptRoot 'COMPARISON.md')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-Median([double[]]$Values) {
    if ($Values.Count -eq 0) { throw 'Missing samples' }
    $ordered = @($Values | Sort-Object)
    return ($ordered[[Math]::Floor(($ordered.Count - 1) / 2)] + $ordered[[Math]::Floor($ordered.Count / 2)]) / 2
}
function Format-Decimal([double]$Value, [int]$Places = 2) {
    $Value.ToString("F$Places", [Globalization.CultureInfo]::InvariantCulture)
}

$lines = [Collections.Generic.List[string]]::new()
$lines.Add('# 哪些修改值得保留')
$lines.Add('')
$lines.Add('这里只比较开发过程中的单项改动。[完整版本与原生的对照](RESULTS.md)使用独立的一组测量。[原始数据](results/experiments) · [报告脚本](Comparison.ps1)')
$lines.Add('')
$lines.Add('每项依次启动旧版 A、新版 B、新版 B、旧版 A 四个进程，在每个进程里让库和原生交替先运行，共四轮。各版本每个场景有 8 个库样本和 8 个原生样本。表内列出旧版 / 新版各自的中位数。吞吐比用库的中位数除以同一版本的原生中位数，越高越好。CPU 比按整个进程每操作 CPU 时间计算，越低越好。这里 A、B 表示代码版本，和完整测试里的两次原生重复测量含义不同。')
$lines.Add('')
$lines.Add('同时看绝对速率和比值。原生重复测量也在波动，短测中的变化方向未必能在另一台机器上重现。所有数据都来自本机回环、.NET 10 Release，使用相同的 --match-send 选项。')
$lines.Add('')

function Add-Comparison([string]$Name, [string]$Title, [string[]]$Cases, [int]$Warmup, [int]$Measure) {
    $groups = @{ a = @(); b = @() }
    $links = @()
    $previous = $null
    $os = $null
    foreach ($tag in 'a1','b1','b2','a2') {
        $file = "$Name-$tag.json"
        $d = Get-Content -LiteralPath (Join-Path $Results $file) -Raw | ConvertFrom-Json
        $e = $d.environment
        $time = [DateTimeOffset]$e.Utc
        if ($null -eq $os) { $os = $e.OS }
        if ($e.OS -ne $os -or $e.Framework -ne '.NET 10.0.16' -or $e.Address -ne '127.0.0.1' -or
            ($null -ne $previous -and $time -le $previous) -or $e.Rounds -ne 4 -or !$e.MatchSend -or
            $e.Control -or $e.NativeCancellation -or $e.WarmupMs -ne $Warmup -or $e.DurationMs -ne $Measure -or
            $d.samples.Count -ne 8 * $Cases.Count -or ($d.selected.Name -join ',') -ne ($Cases -join ',')) {
            throw "Unexpected experiment conditions in $file"
        }
        $previous = $time
        foreach ($case in $Cases) {
            $rows = @($d.samples | Where-Object Case -eq $case)
            if ($rows.Count -ne 8) { throw "Missing data for $case in $file" }
            for ($i = 0; $i -lt 8; $i++) {
                $r = $rows[$i]
                $expected = if ($i % 4 -in 0,3) { 'Socket' } else { 'SpscSockets' }
                if ($r.Engine -ne $expected -or $r.Round -ne 1 + [Math]::Floor($i / 2) -or
                    $r.Operations -le 0 -or $r.Bytes -ne 64L * $r.Operations -or $r.Seconds -le 0 -or
                    $r.CpuSeconds -le 0 -or $r.Allocated -lt 0 -or
                    [Math]::Abs($r.MiBs - $r.Bytes / $r.Seconds / 1048576) -gt 0.00001 -or
                    [Math]::Abs($r.CpuNsPerOp - $r.CpuSeconds * 1e9 / $r.Operations) -gt 0.00001) {
                    throw "Invalid sample for $case in $file"
                }
            }
        }
        $groups[$tag.Substring(0,1)] += $d.samples
        $links += "[$($tag.ToUpperInvariant())](results/experiments/$file)"
    }
    $lines.Add("### $Title")
    $lines.Add('')
    $lines.Add("$os，每次预热 $Warmup ms、计时 $Measure ms。$($links -join ' · ')")
    $lines.Add('')
    $lines.Add('| 场景 | 原生 MiB/s | 库 MiB/s | 吞吐比 | 库 CPU ns/op | CPU 比 |')
    $lines.Add('| --- | ---: | ---: | ---: | ---: | ---: |')
    foreach ($case in $Cases) {
        $pair = foreach ($arm in 'a','b') {
            $rows = @($groups[$arm] | Where-Object Case -eq $case)
            $raw = @($rows | Where-Object Engine -eq Socket)
            $lib = @($rows | Where-Object Engine -eq SpscSockets)
            $n = Get-Median $raw.MiBs
            $l = Get-Median $lib.MiBs
            $cpu = Get-Median $lib.CpuNsPerOp
            [pscustomobject]@{
                Native = Format-Decimal $n
                Library = Format-Decimal $l
                Throughput = (Format-Decimal (100 * $l / $n)) + '%'
                Cost = Format-Decimal $cpu 0
                CpuRatio = (Format-Decimal (100 * $cpu / (Get-Median $raw.CpuNsPerOp))) + '%'
            }
        }
        $lines.Add("| $case | $($pair.Native -join ' / ') | $($pair.Library -join ' / ') | $($pair.Throughput -join ' / ') | $($pair.Cost -join ' / ') | $($pair.CpuRatio -join ' / ') |")
    }
    $lines.Add('')
}

$lines.Add('## 小消息发送')
$lines.Add('')
$lines.Add('A 在发送带帧头的消息和文本时从 ArrayPool 租用数组。B 在队列空闲、未设发送超时且编码后线上长度为 1 到 512 字节时使用栈内存，立即尝试一次非阻塞写入。只有未写完的后缀需要租用数组。两组使用同一基准程序，库中仅改动 SendQueue。udp-fixed 走原有的二进制发送路径，可用来观察未改变的路径有多大波动。')
$lines.Add('')
$cases = 'tcp-frame-tx','tcp-text-tx','udp-text','udp-fixed'
Add-Comparison 'windows' 'Windows 发送' $cases 550 1200
Add-Comparison 'linux' 'Ubuntu 发送' $cases 550 1200
$lines.Add('## 固定对端 UDP 接收')
$lines.Add('')
$lines.Add('两组都已启用小消息发送改动。A 的 UdpClient 走通用接收循环，B 为固定对端单独调用 ReceiveAsync，复用已知的对端，也不用检查多播组和会话。udp-fast 仍走通用的无目的地址信息路径。B 当时还有一项只涉及 TcpServer 的试验，这两项 UDP 测试均不创建 TcpServer。')
$lines.Add('')
Add-Comparison 'receive' 'Ubuntu 接收' @('udp-fast','udp-fixed') 600 1400
$lines.Add('## Windows 同时建立 1,024 条连接')
$lines.Add('')
$lines.Add('每轮每条连接都要完成第一次回显，再连续运行 3 秒，核对所有消息和关闭次数。下表列出每一轮，时间从提交第一条请求起算。每条连接的最大值从本次连接请求开始算，不含排在它前面的其他连接。')
$lines.Add('')
$lines.Add('| 版本 | 何时开始收发 | 并行接入数 | 轮次 | 提交完 s | Agent 就绪 s | 全部首回 s | 单连接 P99 / 最大值 ms |')
$lines.Add('| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |')
foreach ($name in '16-before','16-new','32-new','idle-new','ready') {
    $file = "start-$name.json"
    $d = Get-Content -LiteralPath (Join-Path $Results $file) -Raw | ConvertFrom-Json
    if ($d.Results.Count -ne $d.Cycles -or $d.RequestedSeconds -ne 3 -or
        $d.IdleStart -ne ($name -in 'idle-new','ready')) { throw "Incomplete stress data in $file" }
    $variant = if ($name -eq 'ready') { '保留版' } elseif ($name -eq '16-before') { '原版' } else { '提前等待下次接入' }
    $start = if ($d.IdleStart) { '等全部连接就绪' } else { '各自就绪时' }
    foreach ($r in $d.Results) {
        if ($r.Clients -ne 1024 -or $r.Replies -lt 1024 -or $r.Sends -ne 2 * $r.Replies -or
            $r.ServerCloses -ne $r.Clients * $r.Cycle -or $r.AgentCloses -ne $r.ServerCloses) {
            throw "Inconsistent connection counts in $file"
        }
        $lines.Add("| [$variant](results/experiments/$file) | $start | $($d.AcceptConcurrency) | $($r.Cycle) | $(Format-Decimal $r.SubmitSeconds 3) | $(Format-Decimal $r.ConnectSeconds 3) | $(Format-Decimal $r.AllRepliedSeconds 3) | $(Format-Decimal $r.ConnectP99Ms) / $(Format-Decimal $r.ConnectMaxMs) |")
    }
}
$lines.Add('')
$lines.Add('提前等待下次接入、把接入并发提高到 32 都没有表现出稳定优势。保留原来的接入流程，默认并发为 16。提交连接时同时高频收发会让发起连接的循环也变慢。若设备可接受先连接再开始业务，可以等连接就绪后统一启动。完整测试仍使用更繁忙的逐个就绪即发送方式。')
Set-Content -LiteralPath $Output -Value $lines -Encoding utf8
Write-Output "Report written to $Output"
