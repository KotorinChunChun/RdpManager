[CmdletBinding()]
param(
    [string]$DotNetPath = 'dotnet',
    [switch]$Offline,
    [ValidateSet('All', 'WebRTC', 'DualMonitor')]
    [string]$Suite = 'All'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$run = 'screen-regression-' + [Guid]::NewGuid().ToString('N')
$output = Join-Path $root ".scratch/$run"
$product = Join-Path $root 'src/RdpManager/RdpManager.csproj'
$version = ([xml](Get-Content -Raw -LiteralPath $product)).Project.PropertyGroup.Version
$logs = Join-Path $root "dev/history/v$version/logs/$run"
New-Item -ItemType Directory -Path $output, $logs | Out-Null
Write-Host "ログ保存先 $logs"

function Invoke-LoggedCommand([string]$Name, [string]$Executable, [string[]]$CommandArguments) {
    $PSNativeCommandUseErrorActionPreference = $false
    $log = Join-Path $logs "$Name.log"
    Write-Host "=== $Name ==="
    try {
        & $Executable @CommandArguments 2>&1 | Tee-Object -FilePath $log | Out-Host
        if ($LASTEXITCODE -eq 0) { return $true }
        "終了コード $LASTEXITCODE" | Tee-Object -FilePath $log -Append | Out-Host
    } catch {
        $_.ToString() | Tee-Object -FilePath $log -Append | Out-Host
    }
    return $false
}

$project = Join-Path $PSScriptRoot 'RdpManager.App.Tests/RdpManager.App.Tests.csproj'
$buildArguments = @('build', $project, '-c', 'Release', '--nologo', '-warnaserror', '-o', $output)
if ($Offline) { $buildArguments += '--no-restore' }

$results = [ordered]@{}
if ($Suite -in @('All', 'WebRTC')) { $results['WebRTC'] = 'SKIP' }
if ($Suite -in @('All', 'DualMonitor')) { $results['DualMonitor'] = 'SKIP' }
if (Invoke-LoggedCommand 'dotnet-build' $DotNetPath $buildArguments) {
    $testAssembly = Join-Path $output 'RdpManager.App.Tests.dll'
    if ($results.Contains('WebRTC')) {
        $results.WebRTC = if (Invoke-LoggedCommand 'WebRTC' $DotNetPath @($testAssembly, '--webrtc')) { 'PASS' } else { 'FAIL' }
    }

    if ($results.Contains('DualMonitor')) {
        $nativeBuild = Join-Path $PSScriptRoot 'Build-ScreenRegressionNative.ps1'
        $nativeArguments = @('-NoProfile', '-File', $nativeBuild, '-OutputDirectory', $output)
        if ($Offline) { $nativeArguments += '-Offline' }
        $pwsh = Join-Path $PSHOME 'pwsh.exe'
        $fixture = Join-Path $output 'rdpmanager-monitor-probe.exe'
        $results.DualMonitor = if ((Invoke-LoggedCommand 'native-build' $pwsh $nativeArguments) -and
            (Invoke-LoggedCommand 'DualMonitor' $DotNetPath @($testAssembly, '--embedded-monitor-check', $fixture))) {
            'PASS'
        } else {
            'FAIL'
        }
    }
}

$results | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $logs 'results.json') -Encoding utf8
foreach ($name in $results.Keys) {
    Write-Host "$name $($results[$name])"
}
if ($results.Values -contains 'FAIL' -or $results.Values -contains 'SKIP') { exit 1 }
exit 0
