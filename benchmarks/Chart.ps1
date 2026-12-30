param(
    [Parameter(Mandatory)] [object[]]$Points,
    [Parameter(Mandatory)] [string]$Path
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$invariant = [Globalization.CultureInfo]::InvariantCulture
$names = @{
    'tcp64' = 'TCP  ·  64 B 回显'
    'tcp4096' = 'TCP  ·  4 KiB 回显'
    'tcp8x64' = 'TCP  ·  8 路并发'
    'tcp-frame' = 'TCP  ·  长度分帧'
    'tcp-text' = 'TCP  ·  中文文本'
    'tcp-fanout' = 'TCP  ·  8 路群发'
    'tcp-burst' = 'TCP  ·  突发写入'
    'tcp-rx' = 'TCP  ·  持续接收'
    'tcp-tx' = 'TCP  ·  16 KiB 发送'
    'tcp-tx64' = 'TCP  ·  64 B 发送'
    'tcp-events' = 'TCP  ·  发送事件'
    'tcp-frame-tx' = 'TCP  ·  长度帧发送'
    'tcp-text-tx' = 'TCP  ·  文本帧发送'
    'udp64' = 'UDP  ·  64 B 回显'
    'udp1200' = 'UDP  ·  1,200 B 回显'
    'udp-text' = 'UDP  ·  中文文本'
    'udp-fast' = 'UDP  ·  纯单播'
    'udp-fixed' = 'UDP  ·  固定对端'
    'udp-session' = 'UDP  ·  设备会话'
    'udp-duplex' = 'UDP  ·  收发同时开启'
    'udp-tx' = 'UDP  ·  只发送'
}
$rows = @($Points | Where-Object OS -eq 'windows')
# The ratio of two medians can lie outside the range of paired ratios.
# Keep the same linear scale on both hosts, including every point and interval.
$values = @($Points.Low) + @($Points.High) + @($Points.Ratio)
$extent = $values | Measure-Object -Minimum -Maximum
$limit = [Math]::Max(20, 10 * [Math]::Ceiling([Math]::Max(100 - $extent.Minimum, $extent.Maximum - 100) / 10))
$left = [Math]::Max(0, 100 - $limit)
$right = 100 + $limit
$height = 238 + 43 * $rows.Count
$end = $height - 66
function Get-Position([double]$Ratio) { return [int](360 * ($Ratio - $left) / ($right - $left) - 180) }
$svg = [Collections.Generic.List[string]]::new()
$svg.Add(@"
<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 1260 $height" width="1260" height="$height" role="img" aria-labelledby="title desc">
<title id="title">VelaSockets 与原生 Socket 的回环吞吐比</title>
<desc id="desc">点表示各自多轮吞吐量中位数之比，横线表示同轮配对吞吐比从最小到最大。深色竖线为原生 Socket 的 100%。</desc>
<style>text {font-family:'Segoe UI','Microsoft YaHei','Noto Sans CJK SC',sans-serif;fill:#142d3e;font-size:17px;font-variant-numeric:tabular-nums} .small{font-size:15px;fill:#506779}.bold{font-weight:650}.right{text-anchor:end}.center{text-anchor:middle}</style>
<rect width="1260" height="$height" fill="#ffffff"/>
<text x="36" y="48" class="bold" style="font-size:29px">VelaSockets  /  原生 Socket</text>
<text x="36" y="81" class="small">同机吞吐量　·　.NET 10　·　原生基准为 100%　·　数值越高越好</text>
<line x1="36" x2="1224" y1="100" y2="100" stroke="#ccdae2"/>
<text x="36" y="138" class="bold">测试场景</text>
"@)
for ($i=0; $i -lt $rows.Count; $i++) {
    $y = 193 + 43 * $i
    if ($i % 2 -eq 0) { $svg.Add("<rect x='26' y='$($y - 21)' width='1208' height='42' fill='#f2f6f8'/>") }
    $svg.Add("<text x='36' y='$($y + 6)'>$($names[$rows[$i].Case])</text>")
}
foreach ($platform in 'windows','linux') {
    if ($platform -eq 'windows') { $origin = 450; $label = 'Windows x64'; $color = '#086795' }
    else { $origin = 952; $label = 'Ubuntu 24.04  ·  实体机'; $color = '#087661' }
    $svg.Add("<text class='bold center' x='$origin' y='128' style='fill:$color'>$label</text>")
    foreach ($tick in @($left, 100, $right)) {
        $x = $origin + (Get-Position $tick)
        $stroke = if ($tick -eq 100) { '#6a8391' } else { '#d2dde3' }
        $svg.Add("<line x1='$x' x2='$x' y1='171' y2='$end' stroke='$stroke'/>")
        $svg.Add("<text class='small center' x='$x' y='157'>$tick%</text>")
    }
    $x = $origin + (Get-Position 90)
    $svg.Add("<line x1='$x' x2='$x' y1='171' y2='$end' stroke='#b47429' stroke-dasharray='4 4'/>")
    for ($i=0; $i -lt $rows.Count; $i++) {
        $p = $Points | Where-Object { $_.OS -eq $platform -and $_.Case -eq $rows[$i].Case }
        $y = 193 + 43 * $i
        $lo = $origin + (Get-Position $p.Low)
        $hi = $origin + (Get-Position $p.High)
        $x = $origin + (Get-Position $p.Ratio)
        $value = $p.Ratio.ToString('F1', $invariant)
        $svg.Add("<g><title>$($p.Case)  $value%  [$($p.Low.ToString('F1',$invariant))%, $($p.High.ToString('F1',$invariant))%]</title>")
        $svg.Add("<line x1='$lo' x2='$hi' y1='$y' y2='$y' stroke='$color' stroke-opacity='0.5' stroke-width='4' stroke-linecap='round'/>")
        $svg.Add("<circle cx='$x' cy='$y' r='6' fill='$color' stroke='white' stroke-width='1.5'/>")
        $svg.Add("<text class='bold right' x='$($origin + 265)' y='$($y + 6)' style='fill:$color'>$value%</text></g>")
    }
}
$svg.Add("<text class='small' x='36' y='$($height - 24)'>圆点为吞吐中位数之比，横线为同轮配对比例的最小值至最大值。虚线为本次采用的 90% 工程目标。</text></svg>")
Set-Content -LiteralPath $Path -Encoding utf8 -Value $svg
