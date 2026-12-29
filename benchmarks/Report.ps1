[CmdletBinding()]
param(
    [string]$Results = (Join-Path $PSScriptRoot "results"),
    [string]$Output = (Join-Path $PSScriptRoot "RESULTS.md")
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
$invariant = [Globalization.CultureInfo]::InvariantCulture

function Get-SampleMedian([double[]]$Values) {
    if ($Values.Count -eq 0) { throw "No samples" }
    $ordered = @($Values | Sort-Object)
    return ($ordered[[Math]::Floor(($ordered.Count - 1) / 2)] + $ordered[[Math]::Floor($ordered.Count / 2)]) / 2
}

function Format-Number([double]$Value, [int]$Places = 1) {
    return $Value.ToString("F$Places", $invariant)
}

function Compare-Samples($Native, $Library, [string]$Metric) {
    $n = Get-SampleMedian $Native.$Metric
    $l = Get-SampleMedian $Library.$Metric
    return "$(Format-Number $n) / $(Format-Number $l)"
}

$lines = [Collections.Generic.List[string]]::new()
$points = [Collections.Generic.List[object]]::new()
$summary = [Collections.Generic.List[string]]::new()
$runs = @{}
$timingPlan = $null
function Add-ManagedResults {
    $lines.Add('## 应用层单项计时')
    $lines.Add('')
    $lines.Add('每格为每条消息的纳秒数 / 计时线程新增的托管字节数，取多轮中位数。每批 256 条。使用库的实际事件分发、分帧器和编码代码，计时中没有网络 I/O。各项独立执行，不能把它们相加当作一次 Send 或往返的耗时。')
    $lines.Add('')
    $labels = [ordered]@{
        'receive-1'='分发一次接收事件，1 个订阅者'
        'send-event'='分发一次发送成功事件，1 个订阅者'
        'prefix-merged'='连续长度帧，复制、拆帧、分发'
        'prefix-split'='每 23 B 到达一次，复制、拼帧、分发'
        'lines-merged'='连续 LF 行，复制、拆行、分发'
        'fixed-merged'='连续定长帧，复制、拆帧、分发'
        'binary-prefix'='在已有缓冲区写入长度头和 60 B 正文'
        'utf8-prefix'='已有中文字符串，计算 UTF-8 长度并写入带头帧'
        'spsc-pair'='SpscBuffers 的一次写入和读出，单线程分批'
    }
    $resultsByOs = @{}
    foreach ($platform in 'windows','linux') {
        $d = Get-Content -LiteralPath (Join-Path $Results "$platform-managed.json") -Raw | ConvertFrom-Json
        $e = $d.environment
        $runs[$platform] = $e
        if ($platform -eq 'linux' -and ($e.Rounds -ne $runs.windows.Rounds -or
            $e.DurationMs -ne $runs.windows.DurationMs -or $e.WarmupMs -ne $runs.windows.WarmupMs)) {
            throw 'Managed measurement parameters differ across hosts.'
        }
        if ($platform -eq 'windows' -and $d.samples.Name -contains 'receive-id') {
            $labels.Insert(1, 'receive-id', '再加 1 个订阅者，读取 ConnectionId')
            $labels.Insert(2, 'receive-remote', '再加 1 个订阅者，读取一次 Remote 快照')
            $labels.Insert(3, 'receive-text', '再加 1 个订阅者，读取一次 Text')
        }
        if ($e.Batch -ne 256 -or $d.samples.Count -ne $labels.Count * $e.Rounds) { throw 'Incomplete managed data' }
        $resultsByOs[$platform] = @{}
        foreach ($name in $labels.Keys) {
            $rows = @($d.samples | Where-Object Name -eq $name | Sort-Object Round)
            if ($rows.Count -ne $e.Rounds) { throw "Missing managed case $name" }
            for ($i=0; $i -lt $rows.Count; $i++) {
                $r = $rows[$i]
                if ($r.Round -ne $i+1 -or $r.Messages -le 0 -or $r.Seconds -le 0 -or $r.Messages % $e.Batch -ne 0 -or
                    $r.Allocated -lt 0 -or [Math]::Abs($r.Seconds * 1e9 / $r.Messages - $r.NsPerMessage) -gt 0.00001 -or
                    [Math]::Abs($r.Allocated / $r.Messages - $r.BytesPerMessage) -gt 0.00001) {
                    throw "Invalid managed sample $platform $name"
                }
            }
            $resultsByOs[$platform][$name] = "$(Format-Number (Get-SampleMedian $rows.NsPerMessage) 2) / $(Format-Number (Get-SampleMedian $rows.BytesPerMessage) 3)"
        }
        $lines.Add("[$($e.OS) 原始记录](results/$platform-managed.json)每项预热 $($e.WarmupMs) ms，测量 $($e.Rounds) 轮，每轮 $($e.DurationMs) ms。")
        $lines.Add('')
    }
    $lines.Add('| 操作 | Windows | Ubuntu 实体机 |')
    $lines.Add('| --- | ---: | ---: |')
    foreach ($name in $labels.Keys) {
        $lines.Add("| $($labels[$name]) | $($resultsByOs.windows[$name]) | $($resultsByOs.linux[$name]) |")
    }
    $lines.Add('')
    $lines.Add('分帧项每帧线上长度为 64 B。输入复制模拟数据进入读缓冲区，包含校验用的短回调。编码项复用输出数组，未包含解码为新字符串的分配。队列项只测底层 long 环形缓冲区，不含封装的限额、加锁、网络操作和跨线程交接。')
    $lines.Add('')
    if ($labels.Contains('receive-remote')) {
        $lines.Add('标注“再加”的三项各自有两个订阅者，第一个仍只读正文长度和首字节。第二个分别读取 ID、远端地址或解码得到的字符串。读取 Remote 时返回独立的端点和 IP 地址，读取 Text 时创建字符串。同一条消息需要多次访问时，可将结果保存在局部变量中。直接 Reply(msg.Data) 无需这两项转换。')
        $lines.Add('')
    }
}

$lines.Add('# SpscSockets 应用层与同机性能')
$lines.Add('')
$lines.Add('Windows 和 Ubuntu 实体机各自在本机运行。使用相同驱动与系统 Socket 对照，同时记录独立的应用层计时和 TcpAgent、TcpServer 多连接压力测试。[方法与复现](README.md) · [生成脚本](Report.ps1) · [单项修改前后对照](COMPARISON.md) · [双机验收](INTEROP.md) · [首轮 21 项数据](results/preview-1/README.md) · [跨机 Wi-Fi 互通](WIFI.md)')
$lines.Add('')
$summaryAt = $lines.Count
$summary.Add('| 测试机 | 场景数 | 吞吐比中位数 | 同轮配对中位数 | 最低吞吐比 | 低于 90% | CPU 时间比中位数 | 同轮原生差异中位数 |')
$summary.Add('| --- | ---: | ---: | ---: | --- | ---: | ---: | ---: |')
Add-ManagedResults
$lines.Add('## 同机原生对照')
$lines.Add('')
$lines.Add('![两平台各场景吞吐比例与波动范围](throughput.svg)')
$lines.Add('')
$lines.Add('原生 A 与 B 运行同一份代码，B/A 用来观察重复测量自身的变化。每轮轮换三个位置，速率、往返时间和每操作分配都取中位数。斜杠左侧是 A 和 B 的全部样本合并后的原生基线，右侧是 SpscSockets。吞吐和 CPU 比均以原生为 100%。吞吐越高越好，CPU、延迟和分配量越低越好。')
$lines.Add('')
$lines.Add('配对列为每轮库速率除以当轮两次原生速率均值，依次列出最小值、中位数和最大值。不同的调度、内核缓冲、合并写入等因素都会影响结果。比值超过 100% 不足以证明库更快。90% 是本次排查单个场景的检查线。')
$lines.Add('')

foreach ($platform in 'windows','linux') {
    $path = Join-Path $Results "$platform-net10.json"
    $data = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    $meta = $data.environment
    $version = if ($meta.PSObject.Properties['Library']) { $meta.Library } else { '' }
    $plan = "$version/$($meta.Rounds)/$($meta.DurationMs)/$($meta.WarmupMs)/$($data.selected | ConvertTo-Json -Compress)"
    if ($null -eq $timingPlan) { $timingPlan = $plan }
    if ($plan -ne $timingPlan -or $runs[$platform].Framework -ne $meta.Framework -or $runs[$platform].OS -ne $meta.OS -or
        ($version -and ($runs[$platform].Library -ne $version -or $runs[$platform].Address -ne $meta.Address))) {
        throw "Inconsistent release or measurement parameters for $platform"
    }
    if (!$meta.Control -or !$meta.MatchSend -or $meta.Rounds % 6 -ne 0 -or $meta.Rounds -lt 6 -or
        $data.samples.Count -ne 3 * $meta.Rounds * $data.selected.Count -or
        $meta.Address -ne '127.0.0.1' -or $meta.NativeCancellation -or $meta.ReadSize -ne 16384) {
        throw "Incomplete or non-comparable benchmark $platform"
    }
    $lines.Add("### $($meta.OS) · $($meta.Framework)")
    $lines.Add('')
    $lines.Add("[$($meta.Rounds) 轮原始数据](results/$platform-net10.json)，每组预热 $($meta.WarmupMs) ms，测量 $($meta.DurationMs) ms。$($meta.Architecture)，$($meta.Cpus) 个逻辑处理器。")
    $lines.Add('')
    $lines.Add('| 场景 | 速率单位 | 原生 / 库 | 吞吐比 | 原生 B/A | 配对（低 / 中 / 高） | P50 μs | P99 μs | B/op | CPU 比 |')
    $lines.Add('| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |')
    $ratios = @()
    $cpuRatios = @()
    $pairedRatios = @()
    $rawSpread = @()
    $drift = @()
    $seen = @{}
    $positions = 'Socket','SpscSockets','SocketRepeat'
    $permutations = '012','210','120','021','201','102'
    foreach ($scenario in $data.selected) {
        $name = $scenario.Name
        if ($seen.ContainsKey($name)) { throw "Repeated case $name" }
        $seen[$name] = $true
        $rows = @($data.samples | Where-Object Case -eq $name)
        $a = @($rows | Where-Object Engine -eq 'Socket')
        $b = @($rows | Where-Object Engine -eq 'SocketRepeat')
        $l = @($rows | Where-Object Engine -eq 'SpscSockets')
        $n = $a + $b
        if ($a.Count -ne $meta.Rounds -or $b.Count -ne $meta.Rounds -or $l.Count -ne $meta.Rounds) {
            throw "Incomplete samples for $name."
        }
        for ($i = 0; $i -lt $rows.Count; $i++) {
            $r = $rows[$i]
            $round = [int][Math]::Floor($i / 3)
            $order = $permutations[$round % 6]
            $engine = $positions[[int][string]$order[$i % 3]]
            if ($r.Round -ne $round + 1 -or $r.Engine -ne $engine -or $r.Operations -le 0 -or $r.Seconds -le 0 -or
                $r.Bytes -ne [long]$scenario.Size * $r.Operations -or $r.Allocated -lt 0 -or $r.CpuSeconds -lt 0 -or
                $r.P50 -lt 0 -or $r.P50 -gt $r.P95 -or $r.P95 -gt $r.P99 -or
                [Math]::Abs($r.MiBs - $r.Bytes / $r.Seconds / 1048576) -gt 0.00001 -or
                [Math]::Abs($r.Mps - $r.Operations / $r.Seconds / 1e6) -gt 0.00001 -or
                [Math]::Abs($r.AllocPerOp - $r.Allocated / $r.Operations) -gt 0.00001 -or
                [Math]::Abs($r.CpuNsPerOp - $r.CpuSeconds * 1e9 / $r.Operations) -gt 0.00001) {
                throw "Invalid sample $name, $engine, round $($round+1)"
            }
        }
        $pairs = for ($i=0; $i -lt $meta.Rounds; $i++) {
            200 * $l[$i].MiBs / ($a[$i].MiBs + $b[$i].MiBs)
        }
        $pairedRatios += Get-SampleMedian $pairs
        for ($i=0; $i -lt $meta.Rounds; $i++) {
            $rawSpread += 200 * [Math]::Abs($a[$i].MiBs - $b[$i].MiBs) / ($a[$i].MiBs + $b[$i].MiBs)
        }
        $ratio = 100 * (Get-SampleMedian $l.MiBs) / (Get-SampleMedian $n.MiBs)
        $repeat = 100 * (Get-SampleMedian $b.MiBs) / (Get-SampleMedian $a.MiBs)
        $ratios += $ratio
        $drift += [Math]::Abs(100 - $repeat)
        $cpu = 100 * (Get-SampleMedian $l.CpuNsPerOp) / (Get-SampleMedian $n.CpuNsPerOp)
        $cpuRatios += $cpu
        $range = $pairs | Measure-Object -Minimum -Maximum
        $points.Add([pscustomobject]@{ OS = $platform; Case = $name; Ratio = $ratio; Low = $range.Minimum; High = $range.Maximum; Repeat = $repeat })
        $pairRange = "$(Format-Number $range.Minimum 1) / $(Format-Number (Get-SampleMedian $pairs) 1) / $(Format-Number $range.Maximum 1)%"
        if ($name -in 'tcp-rx', 'tcp-tx', 'tcp-tx64', 'tcp-events', 'tcp-frame-tx', 'tcp-text-tx') {
            $unit = 'MiB/s'
            $rate = Compare-Samples $n $l 'MiBs'
        } else {
            $unit = 'k次/s'
            $rate = "$(Format-Number (1000 * (Get-SampleMedian $n.Mps))) / $(Format-Number (1000 * (Get-SampleMedian $l.Mps)))"
        }
        $p50 = if ($n[0].P50 -gt 0) { Compare-Samples $n $l 'P50' } else { '—' }
        $p99 = if ($n[0].P99 -gt 0) { Compare-Samples $n $l 'P99' } else { '—' }
        $allocation = Compare-Samples $n $l 'AllocPerOp'
        $lines.Add("| $name | $unit | $rate | $(Format-Number $ratio)% | $(Format-Number $repeat)% | $pairRange | $p50 | $p99 | $allocation | $(Format-Number $cpu)% |")
    }
    $lines.Add('')
    $min = ($ratios | Measure-Object -Minimum).Minimum
    $lowest = $points | Where-Object OS -eq $platform | Sort-Object Ratio | Select-Object -First 1
    $below = @($points | Where-Object { $_.OS -eq $platform -and $_.Ratio -lt 90 })
    $os = if ($platform -eq 'windows') { 'Windows' } else { 'Ubuntu' }
    $summary.Add("| $os | $($ratios.Count) | $(Format-Number (Get-SampleMedian $ratios))% | $(Format-Number (Get-SampleMedian $pairedRatios))% | $($lowest.Case) $(Format-Number $min)% | $($below.Count) | $(Format-Number (Get-SampleMedian $cpuRatios))% | $(Format-Number (Get-SampleMedian $rawSpread))% |")
    $lines.Add("各场景吞吐比的中位数为 $(Format-Number (Get-SampleMedian $ratios))%，最低为 $(Format-Number $min)%。每操作 CPU 时间比的中位数为 $(Format-Number (Get-SampleMedian $cpuRatios))%。同一原生代码 B/A 偏离 100% 的绝对值中位数为 $(Format-Number (Get-SampleMedian $drift)) 个百分点。")
    $lines.Add('')
    if ($below.Count -ne 0) {
        $labels = foreach ($p in $below) { "$($p.Case) $(Format-Number $p.Ratio)%" }
        $lines.Add("低于 90% 的场景有 $($labels -join '、')。完整数据保留了这些轮次。")
        $lines.Add('')
    }
    $reordered = ($data.samples | Measure-Object -Property Reordered -Sum).Sum
    $lines.Add("两种 UDP 主动发送场景共观察到 $reordered 个到达位置与发送顺序不同的数据报，已按窗口逐个检查序号。")
    $lines.Add('')
    $stress = Get-Content -Raw -LiteralPath (Join-Path $Results "$platform-stress.json") | ConvertFrom-Json
    $all = $stress.Results
    if ($all.Count -ne $stress.Cycles -or !$all.Count -or $stress.OS -ne $meta.OS -or $stress.Framework -ne $meta.Framework -or
        $stress.Address -ne $meta.Address -or ($version -and $stress.Library -ne $version)) { throw 'Inconsistent stress test' }
    for ($i=0; $i -lt $all.Count; $i++) {
        $r = $all[$i]
        if ($r.Cycle -ne $i+1 -or $r.Clients -ne $all[0].Clients -or $r.Replies -le 0 -or
            $r.Elapsed -lt $r.ConnectSeconds -or $r.Replies * 2 -ne $r.Sends -or
            $r.ServerCloses -ne $r.Cycle * $r.Clients -or $r.ServerCloses -ne $r.AgentCloses) {
            throw 'Stress lifecycle mismatch.'
        }
    }
    $messages = ($all | Measure-Object Replies -Sum).Sum.ToString('N0', $invariant)
    $timings = foreach ($r in $all) { Format-Number $r.ConnectSeconds 3 }
    $lines.Add("[并发与重启测试](results/$platform-stress.json)共 $($all.Count) 轮，每轮 $($all[0].Clients) 条连接。全部连接就绪后继续收发 $($stress.RequestedSeconds) 秒。逐条校验了 $messages 次往返。服务端和 Agent 各收到 $($all[-1].ServerCloses) 次关闭通知。各轮从提交首个连接到最后一个 OnConnect 的耗时依次为 $($timings -join '、') 秒。")
    $lines.Add('')
    if ($null -ne $all[0].PSObject.Properties['SteadyReplies']) {
        $lines.Add('| 轮次 | 提交完 s | Agent 就绪 s | 服务端就绪 s | 每条都收到过回复 s | 单连接建连 P50 / P95 / P99 / 最大值 ms | 稳定期往返/s |')
        $lines.Add('| ---: | ---: | ---: | ---: | ---: | ---: | ---: |')
        foreach ($r in $all) {
            if ($r.SteadyReplies -gt $r.Replies -or $r.SteadyReplies -le 0 -or $r.SteadySeconds -le 0 -or
                $r.AllRepliedSeconds -lt $r.ServerReadySeconds -or $r.ConnectP50Ms -gt $r.ConnectP95Ms -or
                $r.ConnectP95Ms -gt $r.ConnectP99Ms -or $r.ConnectP99Ms -gt $r.ConnectMaxMs) {
                throw 'Inconsistent connection timing.'
            }
            $quantiles = foreach ($v in $r.ConnectP50Ms,$r.ConnectP95Ms,$r.ConnectP99Ms,$r.ConnectMaxMs) { Format-Number $v 2 }
            $lines.Add("| $($r.Cycle) | $(Format-Number $r.SubmitSeconds 3) | $(Format-Number $r.ConnectSeconds 3) | $(Format-Number $r.ServerReadySeconds 3) | $(Format-Number $r.AllRepliedSeconds 3) | $($quantiles -join ' / ') | $(Format-Number ($r.SteadyReplies / $r.SteadySeconds) 0) |")
        }
        $lines.Add('')
        $lines.Add('提交、Agent 就绪、服务端就绪和全部首回均从发起第一条连接计时。单连接建连时延从提交该连接算到它的 OnConnect 入口。稳定期单独从所有连接都完成第一次往返后开始，到停止请求前结束。')
        $lines.Add('')
    }
}
$casesByOs = @(Compare-Object ($points | Where-Object OS -eq windows).Case ($points | Where-Object OS -eq linux).Case)
if ($casesByOs.Count -ne 0) { throw 'Cases do not match across hosts.' }
$summary.Add('')
$summary.Add('把每个场景看作一票，先在场景内取中位数，再跨场景取中位数。原生为 100%，吞吐比越高越好，CPU 时间比越低越好。同轮配对可减少慢速时段集中在某一组的影响。原生差异为同一轮内两次原生速率的绝对差除以两者平均值，再对所有轮次取中位数。')
$summary.Add('')
if ($version) {
    $summary.Add("本轮使用 SpscSockets $version。每台机器记录 $($data.samples.Count) 组同机收发样本。另见[缩短轮换间隔的独立复测](STABILITY.md)，用于检查典型场景和偏离较大的结果。")
    $summary.Add('')
}
$lines.InsertRange($summaryAt, $summary)
$lines.Add('## 结果边界')
$lines.Add('')
$lines.Add('CPU 和分配量按整个测试进程统计，包含驱动端与运行时。单独的应用层计时只看本线程。这两个口径不能直接相减。0.0 B/op 表示按一位小数舍入。加载数据、用户回调、网络链路和设备行为可能显著改变实际结果。')
Set-Content -LiteralPath $Output -Value $lines -Encoding utf8
& (Join-Path $PSScriptRoot 'Chart.ps1') -Points $points.ToArray() -Path (Join-Path (Split-Path -Parent ([IO.Path]::GetFullPath($Output))) 'throughput.svg')
Write-Output "Report written to $Output"
