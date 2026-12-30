#Requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('net8.0','net10.0')][string]$Framework = 'net10.0')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# The unguarded consumer build is expected to fail. Check exit codes explicitly.
$PSNativeCommandUseErrorActionPreference = $false
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    [xml]$props = Get-Content -LiteralPath 'Directory.Build.props' -Raw
    $version = $props.Project.PropertyGroup.Version
    $archive = "artifacts/VelaSockets-$version-local.zip"
    if (!(Test-Path -LiteralPath $archive)) { throw 'Run pwsh -File Pack.ps1 first.' }

    $dir = (New-Item -ItemType Directory -Path "artifacts/consumer-$([Guid]::NewGuid().ToString('N'))").FullName
    $feed = Join-Path $dir 'feed'
    Expand-Archive -LiteralPath $archive -DestinationPath $feed
    $expected = @("VelaSockets.$version.nupkg", 'SpscBuffers.0.1.0.nupkg', 'VelaSockets.LICENSE', 'SpscBuffers.LICENSE')
    foreach ($line in Get-Content -LiteralPath (Join-Path $feed 'SHA256SUMS')) {
        if ($line -notmatch '^([a-f0-9]{64})  ([a-zA-Z0-9_.-]+)$') { throw 'Malformed SHA256SUMS' }
        $file = $Matches[2]
        if ($file -cnotin $expected -or (Get-FileHash -LiteralPath (Join-Path $feed $file)).Hash -ne $Matches[1]) {
            throw "Unexpected file or hash mismatch for $file"
        }
        $expected = @($expected | Where-Object { $_ -cne $file })
    }
    if ($expected.Count -ne 0) { throw "Missing checksums for $expected" }

    $licenses = @{ VelaSockets = 'LICENSE'; SpscBuffers = 'third_party/SpscBuffers/LICENSE' }
    foreach ($name in $licenses.Keys) {
        $original = (Get-FileHash -LiteralPath $licenses[$name]).Hash
        if ((Get-FileHash -LiteralPath (Join-Path $feed "$name.LICENSE")).Hash -ne $original) {
            throw "Incorrect license for $name in the offline ZIP."
        }
    }
    $unpacked = Join-Path $dir 'library'
    [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $feed "VelaSockets.$version.nupkg"), $unpacked)
    [xml]$spec = Get-Content -LiteralPath (Join-Path $unpacked 'VelaSockets.nuspec') -Raw
    if ($spec.package.metadata.id -cne 'VelaSockets' -or $spec.package.metadata.version -cne $version) {
        throw 'The NuGet package identity does not match VelaSockets and its project version.'
    }
    $dll = Join-Path $unpacked "lib/$Framework/VelaSockets.dll"
    if ([Reflection.AssemblyName]::GetAssemblyName($dll).Name -cne 'VelaSockets') {
        throw "Unexpected $Framework assembly name."
    }
    $license = $spec.package.metadata.license
    if ($license.type -cne 'file' -or $license.InnerText -cne 'LICENSE' -or
        (Get-FileHash -LiteralPath (Join-Path $unpacked 'LICENSE')).Hash -ne (Get-FileHash -LiteralPath 'LICENSE').Hash) {
        throw 'The NuGet package must reference and include the repository license.'
    }

    # No project references, no pre-populated global package cache or network sources.
    $project = Join-Path $dir 'Consumer.csproj'
    $config = Join-Path $dir 'NuGet.Config'
    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFrameworks>$Framework</TargetFrameworks>
    <LangVersion>12.0</LangVersion>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <EnableNETAnalyzers>true</EnableNETAnalyzers>
    <WarningsAsErrors>CA1416</WarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="VelaSockets" Version="[$version]" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $project -Encoding utf8
    @'
<configuration>
  <packageSources><clear /><add key="offline" value="feed" /></packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="offline"><package pattern="*" /></packageSource>
  </packageSourceMapping>
</configuration>
'@ | Set-Content -LiteralPath $config -Encoding utf8
    @'
using VelaSockets;
internal static class CompileGuard
{
    public static void Configure(UdpNode node)
    {
#if !UNGUARDED
        if (OperatingSystem.IsLinux())
#endif
            node.ReusePort = true;
    }
}
'@ | Set-Content -LiteralPath (Join-Path $dir 'CompileGuard.cs') -Encoding utf8
    Copy-Item -LiteralPath 'samples/QuickStart/Program.cs' -Destination $dir

    dotnet restore $project --configfile $config --packages (Join-Path $dir 'cache') -p:NuGetAudit=false -m:1
    if ($LASTEXITCODE -ne 0) { throw "Offline restore failed. Check the installed $Framework targeting packs." }
    $diagnostic = dotnet build $project --no-restore -c Release -f $Framework -m:1 -p:DefineConstants=UNGUARDED 2>&1
    if ($LASTEXITCODE -eq 0 -or ($diagnostic -join ' ') -notmatch 'CA1416') {
        throw "Unguarded ReusePort should fail with CA1416. $diagnostic"
    }
    Write-Output 'The unguarded Linux-only option was rejected with CA1416.'
    dotnet build $project --no-restore -c Release -f $Framework -m:1
    if ($LASTEXITCODE -ne 0) { throw 'Guarded consumer build failed.' }
    $bin = Join-Path $dir "bin/Release/$Framework"
    foreach ($package in 'velasockets','spscbuffers') {
        $pkg = if ($package -eq 'velasockets') { "VelaSockets.$version.nupkg" } else { 'SpscBuffers.0.1.0.nupkg' }
        $installed = @(Get-ChildItem -LiteralPath (Join-Path $dir "cache/$package") -File -Filter '*.nupkg' -Recurse)
        if ($installed.Count -ne 1 -or (Get-FileHash -LiteralPath $installed[0].FullName).Hash -ne
            (Get-FileHash -LiteralPath (Join-Path $feed $pkg)).Hash) { throw "Unexpected cached $package package." }
    }
    dotnet (Join-Path $bin 'Consumer.dll')
    if ($LASTEXITCODE -ne 0) { throw 'QuickStart failed.' }
    Write-Output "Verified $Framework with the offline ZIP in $dir"
}
finally {
    Pop-Location
}
