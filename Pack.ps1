[CmdletBinding()]
param([switch]$NoRestore)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $output = Join-Path $PSScriptRoot 'artifacts/packages'
    $null = New-Item -ItemType Directory -Path $output -Force
    [string[]]$extra = @()
    if ($NoRestore) { $extra += '--no-restore' }
    dotnet pack src/VelaSockets/VelaSockets.csproj -c Release -o $output -m:1 @extra
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack failed with exit code $LASTEXITCODE" }

    [xml]$props = Get-Content -LiteralPath Directory.Build.props -Raw
    $version = $props.Project.PropertyGroup.Version
    $library = Join-Path $output "VelaSockets.$version.nupkg"
    $dependency = Join-Path $PSScriptRoot 'third_party/SpscBuffers/SpscBuffers.0.1.0.nupkg'
    if ((Get-FileHash -LiteralPath $dependency -Algorithm SHA256).Hash -ne '4BAA2DD290E03426F6A46A89060AC2DAEFF2B8321A2A1B9144CF0F762B5ABBF8') {
        throw 'Unexpected SpscBuffers package hash.'
    }
    $dependencyCopy = Join-Path $output 'SpscBuffers.0.1.0.nupkg'
    $license = Join-Path $output 'VelaSockets.LICENSE'
    $notice = Join-Path $output 'SpscBuffers.LICENSE'
    Copy-Item -LiteralPath $dependency -Destination $dependencyCopy
    Copy-Item -LiteralPath LICENSE -Destination $license
    Copy-Item -LiteralPath third_party/SpscBuffers/LICENSE -Destination $notice
    $files = @($library, $dependencyCopy, $license, $notice)
    $checksums = Join-Path $output 'SHA256SUMS'
    $files | ForEach-Object {
        $hash = (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash.ToLowerInvariant()
        "$hash  $([IO.Path]::GetFileName($_))"
    } | Set-Content -LiteralPath $checksums -Encoding ascii
    $archive = Join-Path $PSScriptRoot "artifacts/VelaSockets-$version-local.zip"
    Compress-Archive -LiteralPath ($files + @($checksums)) -DestinationPath $archive -Force
    Write-Output "Local NuGet source: $output"
    Write-Output "Offline package archive: $archive"
}
finally {
    Pop-Location
}
