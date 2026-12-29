param(
    [Parameter(Mandatory)] [object[]]$Rows,
    [Parameter(Mandatory)] [string]$Path
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$inv = [Globalization.CultureInfo]::InvariantCulture
$values = @($Rows | ForEach-Object { $_.Ratio; $_.ServerRatio; $_.Low; $_.High })
$range = $values | Measure-Object -Minimum -Maximum
$left = [Math]::Max(0.0, [Math]::Min(80.0, 10 * [Math]::Floor(($range.Minimum - 2) / 10)))
$right = [Math]::Max(120.0, 10 * [Math]::Ceiling(($range.Maximum + 2) / 10))
function Get-X([double]$Value) { return [int](222 + 556 * ($Value - $left) / ($right - $left)) }
$height = 242 + 54 * $Rows.Count
$end = $height - 70
$svg = [Collections.Generic.List[string]]::new()
$svg.Add(@"
<svg xmlns="http://www.w3.org/2000/svg" width="1120" height="$height" viewBox="0 0 1120 $height" role="img" aria-labelledby="title description">
<title id="title">Wi-Fi 两机吞吐实测</title>
<desc id="description">相对两端都使用原生 Socket，蓝色为只在服务端使用库，绿色为两端都使用库，横线为两端都使用库的配对比例范围。</desc>
<style>text{font-family:'Segoe UI','Microsoft YaHei','Noto Sans CJK SC',sans-serif;font-size:17px;fill:#173547;font-variant-numeric:tabular-nums}.subtitle{font-size:15px;fill:#536d7d}.value{font-weight:650;text-anchor:end}.center{text-anchor:middle}.one{fill:#27589d}.both{fill:#00765e}</style>
<rect width="1120" height="$height" rx="10" fill="#fff"/>
<text x="32" y="46" style="font-weight:700;font-size:28px">SpscSockets  /  Wi-Fi 两机吞吐实测</text>
<text x="32" y="79" class="subtitle">Windows ↔ Ubuntu　·　相对两端原生 Socket 的速率　·　越高越好</text>
<line x1="32" x2="1088" y1="100" y2="100" stroke="#cddce3"/>
<text x="32" y="144" style="font-weight:650">场景</text>
<text x="923" y="144" class="value one">仅服务端</text>
<text x="1070" y="144" class="value both">两端都用库</text>
"@)
for ($i=0; $i -lt $Rows.Count; $i++) {
    if ($i % 2 -eq 0) {
        $svg.Add("<rect x='21' width='1078' y='$(172 + 54*$i)' height='54' fill='#f1f6f8'/>")
    }
}
foreach ($tick in @($left,90,100,$right)) {
    $x = Get-X $tick
    $color = if ($tick -eq 90) { '#aa6a25' } elseif ($tick -eq 100) { '#597888' } else { '#cddce3' }
    $extra = if ($tick -eq 90) { "stroke-dasharray='4 5'" } else { '' }
    $svg.Add("<line x1='$x' x2='$x' y1='172' y2='$end' stroke='$color' stroke-width='1.5' $extra/>")
    if ($tick -ne 90) { $svg.Add("<text x='$x' y='145' class='subtitle center'>$tick%</text>") }
}
for ($i=0; $i -lt $Rows.Count; $i++) {
    $r = $Rows[$i]
    $y = 199 + 54*$i
    $one = (Get-X $r.ServerRatio)
    $both = (Get-X $r.Ratio)
    $value = $r.Ratio.ToString('F1',$inv)
    $single = $r.ServerRatio.ToString('F1',$inv)
    $svg.Add("<g><title>$($r.Name)　单端 $single%　双端 $value%　双端同轮范围 $($r.Low.ToString('F1',$inv))–$($r.High.ToString('F1',$inv))%</title>")
    $svg.Add("<text x='32' y='$($y+6)'>$($r.Name)</text>")
    $svg.Add("<line x1='$(Get-X $r.Low)' x2='$(Get-X $r.High)' y1='$($y+6)' y2='$($y+6)' stroke='#70b3a3' stroke-width='4' stroke-linecap='round'/>")
    $svg.Add("<circle cx='$one' cy='$($y-7)' r='5.5' class='one' stroke='white' stroke-width='1.3'/>")
    $svg.Add("<circle cx='$both' cy='$($y+6)' r='6.5' class='both' stroke='white' stroke-width='1.5'/>")
    $svg.Add("<text x='923' y='$($y+6)' class='value one'>$single%</text><text x='1070' y='$($y+6)' class='value both'>$value%</text></g>")
}
$svg.Add("<text x='32' y='$($height-28)' class='subtitle'>圆点表示多轮速率中位数之比。横线表示双端组相对原生的同轮范围。虚线标出 90% 工程目标。</text></svg>")
Set-Content -LiteralPath $Path -Encoding utf8 -Value $svg
