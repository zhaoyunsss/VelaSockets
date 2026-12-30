[CmdletBinding()]
param(
    [switch]$ListCases,
    [string]$Results = (Join-Path $PSScriptRoot 'results'),
    [string]$Output = (Join-Path $PSScriptRoot 'STABILITY.md')
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
function Get-Median([double[]]$Values) {
    if ($Values.Count -eq 0) { throw 'No samples' }
    $v = @($Values | Sort-Object)
    ($v[[Math]::Floor(($v.Count - 1) / 2)] + $v[[Math]::Floor($v.Count / 2)]) / 2
}
function Format-Percent([double]$Value) {
    $Value.ToString('F1', [Globalization.CultureInfo]::InvariantCulture) + '%'
}

function Read-Trials([string]$HostName, [bool]$Short) {
    $name = if ($Short) { "$HostName-short.json" } else { "$HostName-net10.json" }
    $run = & "$PSScriptRoot/Read-BenchmarkRun.ps1" (Join-Path $Results $name)
    $meta = $run.environment
    $plan = if ($Short) { '36/200/500' } else { '12/800/2200' }
    if ("$($meta.Rounds)/$($meta.WarmupMs)/$($meta.DurationMs)" -ne $plan -or
        !$meta.Control -or !$meta.MatchSend -or $meta.NativeCancellation -or
        $meta.Address -ne '127.0.0.1' -or $meta.ReadSize -ne 16384 -or
        $run.samples.Count -ne $meta.Rounds * 3 * $run.selected.Count) { throw "Bad test conditions in $name" }

    $engines = 'Socket','VelaSockets','SocketRepeat'
    $orders = '012','210','120','021','201','102'
    $stats = [ordered]@{}
    foreach ($scenario in $run.selected) {
        $key = $scenario.Name
        $rows = @($run.samples | Where-Object Case -eq $key)
        if ($stats.Contains($key) -or $rows.Count -ne $meta.Rounds * 3) { throw "Incomplete $name $key" }
        for ($i=0; $i -lt $rows.Count; $i++) {
            $r = $rows[$i]
            $round = [int][Math]::Floor($i / 3)
            $expected = $engines[[int][string]$orders[$round % 6][$i % 3]]
            if ($r.Round -ne 1 + $round -or $r.Engine -ne $expected -or $r.Operations -le 0 -or
                $r.Seconds -le 0 -or $r.CpuSeconds -le 0 -or $r.Bytes -ne $r.Operations * $scenario.Size -or
                $r.P99 -lt $r.P95 -or $r.P95 -lt $r.P50 -or $r.P50 -lt 0 -or
                [Math]::Abs($r.MiBs - $r.Bytes / $r.Seconds / 1048576) -gt 0.00001 -or
                [Math]::Abs($r.CpuNsPerOp - 1e9 * $r.CpuSeconds / $r.Operations) -gt 0.00001) {
                throw "Invalid $name $key sample $i"
            }
        }
        $a = @($rows | Where-Object Engine -eq Socket)
        $b = @($rows | Where-Object Engine -eq SocketRepeat)
        $lib = @($rows | Where-Object Engine -eq VelaSockets)
        $raw = $a + $b
        $pairs = for ($i=0; $i -lt $meta.Rounds; $i++) {
            200 * $lib[$i].MiBs / ($a[$i].MiBs + $b[$i].MiBs)
        }
        $drift = for ($i=0; $i -lt $meta.Rounds; $i++) {
            200 * [Math]::Abs($a[$i].MiBs - $b[$i].MiBs) / ($a[$i].MiBs + $b[$i].MiBs)
        }
        $stats[$key] = @{
            Options = ($scenario | ConvertTo-Json -Compress)
            Rate = 100 * (Get-Median $lib.MiBs) / (Get-Median $raw.MiBs)
            Paired = Get-Median $pairs
            Drift = Get-Median $drift
            Cpu = 100 * (Get-Median $lib.CpuNsPerOp) / (Get-Median $raw.CpuNsPerOp)
            P99 = if ($raw[0].P99 -gt 0) { 100 * (Get-Median $lib.P99) / (Get-Median $raw.P99) } else { $null }
        }
    }
    return @{ Stats = $stats; Meta = $meta }
}

$full = @{}
$cases = 'tcp64','tcp4096','tcp8x64','tcp-fanout','udp-text','udp-fixed'
foreach ($os in 'windows','linux') {
    $full[$os] = Read-Trials $os $false
    if ($full[$os].Stats.Count -ne 21) { throw 'Complete the 21-case benchmark first.' }
    foreach ($case in $full[$os].Stats.Keys) {
        $rate = $full[$os].Stats[$case].Rate
        if (($rate -lt 90 -or $rate -gt 110) -and $case -notin $cases) { $cases += $case }
    }
}
if ($ListCases) { return $cases -join ',' }

$lines = [Collections.Generic.List[string]]::new()
$lines.Add('# 缩短轮换间隔后，结果变化多大')
$lines.Add('')
$lines.Add('同一台电脑、相同版本和相同原生代码，先后运行也可能测出不同吞吐。这里用更频繁的轮换检查波动。完整的 [12 轮主测试](RESULTS.md) 仍是主要记录。复测单独保存，所有轮次都参与计算。')
$lines.Add('')
$lines.Add('固定复测 64 B 和 4 KiB TCP 回显、8 路并发、8 路群发、UDP 中文回显与固定对端 UDP。任一平台主测试的吞吐比低于 90% 或高于 110% 时，两台机器都额外复测该场景。')
$lines.Add('')
$lines.Add('主测试每次预热 800 ms、测量 2,200 ms，共 12 轮。复测每次预热 200 ms、测量 500 ms，共 36 轮。三组每轮都重新创建被测对象，按相同的六种排列循环。短窗口减少了同轮三次运行之间的时间间隔，也缩短了预热时间，仍会受线程调度和运行环境影响。')
$lines.Add('')
$lines.Add('每格按“主测试 / 快速轮换”排列。吞吐比、P99 和 CPU 比均为库的中位数除以合并原生样本的中位数。配对比为库与同轮两次原生速率均值之比，再跨轮取中位数。原生差异为同轮两次原生速率之差的绝对值除以均值，再跨轮取中位数。原生差异仅描述重复测量的变化，不是误差上限。P99 和 CPU 比越低越好。')
$lines.Add('')
foreach ($os in 'windows','linux') {
    $trial = Read-Trials $os $true
    $main = $full[$os]
    foreach ($field in 'Library','Framework','OS','Architecture','Cpus','ServerGC') {
        if ($trial.Meta.$field -ne $main.Meta.$field) { throw "$field mismatch for $os" }
    }
    if (Compare-Object -ReferenceObject $cases -DifferenceObject @($trial.Stats.Keys)) { throw "Unexpected cases for $os" }
    $lines.Add("## $($main.Meta.OS)")
    $lines.Add('')
    $lines.Add("[主测试](results/$os-net10.json) · [快速轮换](results/$os-short.json)")
    $lines.Add('')
    $lines.Add('| 场景 | 吞吐比 | 配对比 | 原生差异 | P99 比 | CPU 比 |')
    $lines.Add('| --- | ---: | ---: | ---: | ---: | ---: |')
    foreach ($case in $cases) {
        $a = $main.Stats[$case]
        $b = $trial.Stats[$case]
        if ($a.Options -ne $b.Options) { throw "Inconsistent scenario $case" }
        $cells = foreach ($metric in 'Rate','Paired','Drift','P99','Cpu') {
            if ($null -eq $a[$metric]) { '—' }
            else { "$(Format-Percent $a[$metric]) / $(Format-Percent $b[$metric])" }
        }
        $lines.Add("| $case | $($cells -join ' | ') |")
    }
    $lines.Add('')
}
$lines.Add('## 复现')
$lines.Add('')
$lines.Add('先按[主测试说明](README.md)构建。下列命令中的输出路径可自行指定。将两台机器的复测文件分别保存为 results/windows-short.json 和 results/linux-short.json 后，用 pwsh -File benchmarks/Stability.ps1 生成本页。')
$lines.Add('')
$lines.Add('~~~sh')
$lines.Add("dotnet benchmarks/VelaSockets.Benchmarks/bin/Release/net10.0/VelaSockets.Benchmarks.dll --control --match-send --rounds=36 --warmup=200 --ms=500 --cases=$($cases -join ',') --out=artifacts/benchmarks/short.json")
$lines.Add('~~~')
Set-Content -LiteralPath $Output -Value $lines -Encoding utf8
Write-Output "Report written to $Output"
