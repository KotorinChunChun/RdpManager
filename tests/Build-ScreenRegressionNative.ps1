param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$Offline
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$probeCache = Join-Path $root '.scratch/virtual-monitor-qa'

# Run both builds in the same child process so they share the probe's Cargo cache.
Write-Host '模擬RDPサーバーのビルド'
& (Join-Path $PSScriptRoot 'RdpManager.MonitorProbe/Build.ps1') -Offline:$Offline -OutputDirectory $OutputDirectory

Write-Host '2画面補助プログラムのビルド'
$helperArguments = @{
    OutputDirectory = $OutputDirectory
    WorkspaceDirectory = Join-Path $probeCache 'dual-monitor'
    DebugBuild = $true
    Offline = [bool]$Offline
}
& (Join-Path $root 'tools/Build-DualMonitor.ps1') @helperArguments
