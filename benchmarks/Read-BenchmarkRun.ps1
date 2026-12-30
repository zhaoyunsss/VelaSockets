param([Parameter(Mandatory)][string]$Path)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Preserve the original JSON. Only the library label changed in preview.4.
$run = Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json
foreach ($sample in $run.Samples) {
    if ($sample.Engine -ceq 'SpscSockets') { $sample.Engine = 'VelaSockets' }
}
return $run
