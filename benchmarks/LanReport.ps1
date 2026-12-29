[CmdletBinding()]
param(
    [string]$InputFile = (Join-Path $PSScriptRoot 'results/lan-wifi.json'),
    [string]$Output = (Join-Path $PSScriptRoot 'WIFI.md'),
    [string]$BulkFile = (Join-Path $PSScriptRoot 'results/lan-bulk.json')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$inv = [Globalization.CultureInfo]::InvariantCulture

function Get-Middle([double[]]$Numbers) {
    if ($Numbers.Count -eq 0) { throw 'No observations' }
    $s = @($Numbers | Sort-Object)
    return ($s[[Math]::Floor(($s.Length - 1) / 2)] + $s[[Math]::Floor($s.Length / 2)]) / 2
}
function Format-Decimal([double]$Value, [int]$Places = 1) {
    return $Value.ToString("F$Places", $inv)
}
function Get-Link([string]$From, [string]$To) {
    return [IO.Path]::GetRelativePath([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($From)),
        [IO.Path]::GetFullPath($To)).Replace('\', '/')
}

$data = Get-Content -LiteralPath $InputFile -Raw | ConvertFrom-Json
$plan = $data.Plan
$engines = 'Socket','ServerOnly','SpscSockets'
$names = @{
    'tcp64'='TCP 64 B'
    'tcp4096'='TCP 4 KiB'
    'tcp-text'='TCP 中文文本'
    'udp64'='UDP 64 B'
    'udp1200'='UDP 1,200 B'
    'tcp-upload'='TCP 上传'
    'tcp-download'='TCP 下载'
}
$reports = [Collections.Generic.List[object]]::new()
$expected = $plan.Cases.Count * $plan.Rounds * $engines.Count
if ($data.Samples.Count -ne $expected) { throw "Expected $expected samples, got $($data.Samples.Count)" }

foreach ($case in $plan.Cases) {
    $transfer = $case -in 'tcp-upload','tcp-download'
    $metric = if ($transfer) { 'Mbps' } else { 'OperationsPerSecond' }
    $groups = @{}
    foreach ($engine in $engines) {
        $rows = @($data.Samples | Where-Object { $_.Case -eq $case -and $_.Engine -eq $engine } | Sort-Object Round)
        if ($rows.Count -ne $plan.Rounds) { throw "Partial results for $case $engine" }
        for ($i=0; $i -lt $rows.Count; $i++) {
            $x = $rows[$i]
            if ($x.Round -ne $i + 1 -or $x.Seconds -le 0 -or $x.Attempts -lt $x.Confirmed -or
                $x.Confirmed -lt 1 -or $x.TimedOut -ne $x.Attempts - $x.Confirmed -or
                $x.P50Ms -gt $x.P95Ms -or $x.P95Ms -gt $x.P99Ms) { throw "Invalid $case $engine round $($i+1)" }
            if ($transfer -and $x.Bytes -ne $plan.TransferMiB * 1048576) { throw "Incomplete transfer $case" }
            if ($case.StartsWith('tcp') -and $x.TimedOut -ne 0) { throw "Missing TCP data $case" }
            if ([Math]::Abs($x.Mbps - ($x.Bytes * 8.0 / 1e6 / $x.Seconds)) -gt 0.0001 -or
                [Math]::Abs($x.OperationsPerSecond - ($x.Confirmed / $x.Seconds)) -gt 0.0001) { throw 'Rate mismatch' }
        }
        $groups[$engine] = [pscustomobject]@{
            Values = $rows.$metric
            Rate = Get-Middle $rows.$metric
            P50 = Get-Middle $rows.P50Ms
            P95 = Get-Middle $rows.P95Ms
            P99 = Get-Middle $rows.P99Ms
            Attempts = ($rows | Measure-Object -Property Attempts -Sum).Sum
            Misses = ($rows | Measure-Object -Property TimedOut -Sum).Sum
            Late = ($rows | Measure-Object -Property Late -Sum).Sum
        }
    }
    $raw = $groups.Socket
    $one = $groups.ServerOnly
    $both = $groups.SpscSockets
    $pairs = for ($i=0; $i -lt $plan.Rounds; $i++) { 100 * $both.Values[$i] / $raw.Values[$i] }
    $range = $pairs | Measure-Object -Minimum -Maximum
    $reports.Add([pscustomobject]@{
        Name=$names[$case]; Case=$case; Transfer=$transfer; Raw=$raw; Server=$one; Both=$both
        ServerRatio=100 * $one.Rate / $raw.Rate; Ratio=100 * $both.Rate / $raw.Rate
        Low=$range.Minimum; High=$range.Maximum; Paired=Get-Middle $pairs
    })
}

$md = [Collections.Generic.List[string]]::new()
$md.Add('# Windows 与 Ubuntu 的 Wi-Fi 互通记录')
$md.Add('')
$md.Add('本页用于检查跨机通信、数据完整性和实际链路的变化。判断库的开销请看[同机对照与应用层计时](RESULTS.md)。')
$md.Add('')
$md.Add("通过局域网直接交换数据，Windows 一侧使用 Wi-Fi。SSH 只用于部署和启动。客户端为 $($data.Driver.OS) · $($data.Driver.Runtime)，服务端为 $($plan.Responder.OS) · $($plan.Responder.Runtime)。")
$md.Add('')
$md.Add("每项 $($plan.Rounds) 轮，共 $expected 组记录。原生组两端都用 System.Net.Sockets.Socket。单端组仅 Ubuntu 使用 SpscSockets。双端组 Windows 和 Ubuntu 都使用 SpscSockets。[原始 JSON]($(Get-Link $Output $InputFile)) · [测量方法与复现]($(Get-Link $Output (Join-Path $PSScriptRoot 'README.md'))) · [生成脚本]($(Get-Link $Output $PSCommandPath))")
$md.Add('')
$md.Add('![两端用库相对原生的吞吐比与同轮波动](wifi.svg)')
$md.Add('')
$md.Add('## 吞吐和轮间差异')
$md.Add('')
$md.Add('速率取每组各轮中位数。两列相对值分别将单端和双端速率除以原生速率。最后一列先按轮计算双端相对原生的百分比，再列出范围和中位数。单轮超过 100% 可能来自无线网络或调度变化。')
$md.Add('')
$md.Add('| 场景 | 单位 | 原生 | 单端 | 双端 | 单端相对值 | 双端相对值 | 双端同轮范围（中位） |')
$md.Add('| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |')
foreach ($r in $reports) {
    $unit = if ($r.Transfer) { 'Mbit/s' } else { '往返/s' }
    $md.Add("| $($r.Name) | $unit | $(Format-Decimal $r.Raw.Rate) | $(Format-Decimal $r.Server.Rate) | $(Format-Decimal $r.Both.Rate) | $(Format-Decimal $r.ServerRatio)% | $(Format-Decimal $r.Ratio)% | $(Format-Decimal $r.Low)–$(Format-Decimal $r.High)%（$(Format-Decimal $r.Paired)%） |")
}
$md.Add('')
$md.Add("每轮回显预热 $($plan.WarmupMs) ms，随后测量 $($plan.DurationMs) ms，每次只保留一条未完成的请求。上传和下载各预热 256 KiB，测量 $($plan.TransferMiB) MiB。上传指 Windows 发往 Ubuntu，下载反向。按接收端核对完全部字节计时，上传还包含确认返回的时间。")
$md.Add('')
$md.Add('## 往返延迟')
$md.Add('')
$md.Add('单位为毫秒。每格依次为 P50 / P95 / P99，先按轮统计成功的往返，再分别取中位数。双端组包含客户端收到事件、唤醒等待者的时间。')
$md.Add('')
$md.Add('| 场景 | 原生 | 单端 | 双端 |')
$md.Add('| --- | ---: | ---: | ---: |')
foreach ($r in $reports | Where-Object { !$_.Transfer }) {
    $cells = foreach ($g in $r.Raw,$r.Server,$r.Both) {
        "$(Format-Decimal $g.P50 2) / $(Format-Decimal $g.P95 2) / $(Format-Decimal $g.P99 2)"
    }
    $md.Add("| $($r.Name) | $($cells -join ' | ') |")
}
$md.Add('')
$md.Add('## 完整性与适用范围')
$md.Add('')
$echoes = ($data.Samples | Where-Object { $_.Case -notin 'tcp-upload','tcp-download' } | Measure-Object Confirmed -Sum).Sum
$totalBytes = ($data.Samples | Where-Object { $_.Case -in 'tcp-upload','tcp-download' } | Measure-Object Bytes -Sum).Sum
$md.Add("测量阶段逐条核对了 $($echoes.ToString('N0',$inv)) 次成功回显和 $(Format-Decimal ($totalBytes / 1048576) 0) MiB 单向传输数据。发送队列受理和对端接收分别计量，计入速率的是已接收并核对的数据。")
$md.Add('')
foreach ($r in $reports | Where-Object { $_.Case.StartsWith('udp') }) {
    $cells = foreach ($g in $r.Raw,$r.Server,$r.Both) { "$($g.Misses)/$($g.Attempts)" }
    $late = foreach ($g in $r.Raw,$r.Server,$r.Both) { "$($g.Late)" }
    $md.Add("- $($r.Name) 的超时次数 / 发起次数依次为 $($cells -join '、')。额外收到的过期或序号不匹配回复依次为 $($late -join '、') 次，这些回复未计入成功次数。")
}
$md.Add('')
$md.Add('UDP 超时阈值为 300 ms。单次请求或回复在哪一段丢失无法仅由超时确定。无线干扰、链路重传、CPU 调度、连接启动阶段都会影响结果。这里的单请求往返率和短时单向吞吐适用于本次网络环境，不能用来推断库在其他网络或网卡上的性能上限。')
if ($BulkFile) {
    $repeat = Get-Content -LiteralPath $BulkFile -Raw | ConvertFrom-Json
    $bp = $repeat.Plan
    if ($bp.Cases.Count -ne 2 -or $repeat.Samples.Count -ne 6 * $bp.Rounds) { throw 'Incomplete bulk test' }
    $md.Add('')
    $md.Add('## 短传输复测')
    $md.Add('')
    $md.Add("将每次传输量加到 $($bp.TransferMiB) MiB，重复 $($bp.Rounds) 轮。[复测原始数据]($(Get-Link $Output $BulkFile))。两次实验均保留所有轮次。速率单位为 Mbit/s，合计速率用测量总字节数除以测量总秒数计算。")
    $md.Add('')
    $md.Add('| 每组传输 | 方向 | 组别 | 最低 | 最高 | 速率中位数 | 合计速率 | 中位数比 | 合计速率比 |')
    $md.Add('| --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |')
    foreach ($run in $data,$repeat) {
        foreach ($case in 'tcp-upload','tcp-download') {
            $baseRate = $baseTotal = 0
            foreach ($engine in $engines) {
                $rows = @($run.Samples | Where-Object { $_.Case -eq $case -and $_.Engine -eq $engine } | Sort-Object Round)
                if ($rows.Count -ne $run.Plan.Rounds) { throw "Partial $case $engine" }
                for ($i=0; $i -lt $rows.Count; $i++) {
                    $x = $rows[$i]
                    if ($x.Round -ne $i + 1 -or $x.TimedOut -ne 0 -or $x.Seconds -le 0 -or
                        $x.Bytes -ne $run.Plan.TransferMiB * 1048576 -or $x.Confirmed * 16384 -ne $x.Bytes -or
                        $x.Attempts -ne $x.Confirmed -or [Math]::Abs($x.Mbps - $x.Bytes * 8.0 / 1e6 / $x.Seconds) -gt 0.0001) {
                        throw "Unexpected $case $engine round $($i+1)"
                    }
                }
                $range = $rows.Mbps | Measure-Object -Minimum -Maximum
                $median = Get-Middle $rows.Mbps
                $total = ($rows.Bytes | Measure-Object -Sum).Sum * 8.0 / 1e6 / ($rows.Seconds | Measure-Object -Sum).Sum
                if ($engine -eq 'Socket') { $baseRate = $median; $baseTotal = $total }
                $md.Add("| $($run.Plan.TransferMiB) MiB | $($names[$case]) | $engine | $(Format-Decimal $range.Minimum) | $(Format-Decimal $range.Maximum) | $(Format-Decimal $median) | $(Format-Decimal $total) | $(Format-Decimal (100 * $median / $baseRate))% | $(Format-Decimal (100 * $total / $baseTotal))% |")
            }
        }
    }
    $md.Add('')
    $md.Add('复测中同一方向的中位数比和合计速率比可以落在 100% 两侧。无线链路下短时样本的变动足以影响结论，因此两种统计方式都不用于评判封装开销。')
}
Set-Content -LiteralPath $Output -Value $md -Encoding utf8
& (Join-Path $PSScriptRoot 'LanChart.ps1') -Rows $reports.ToArray() -Path (Join-Path ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Output))) 'wifi.svg')
Write-Output "Verified $expected records. Wrote $Output"
