param(
    [Parameter(Mandatory)][string]$OutputDirectory,
    [switch]$DebugBuild,
    [switch]$Offline,
    [string]$WorkspaceDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$scratch = if ($WorkspaceDirectory) { $WorkspaceDirectory } else { Join-Path $root '.scratch/dual-monitor' }
$source = Join-Path $root 'src/RdpManager.DualMonitor'
$vendor = Join-Path $scratch 'IronRDP'
$revision = '1a54d7a66f5f777cd4edcd207af750f42d981ffb'
if (-not (Test-Path -LiteralPath $vendor)) {
    $upstream = 'https://github.com/Devolutions/IronRDP.git'
    $cachedUpstream = Join-Path $root '.scratch/virtual-monitor-qa/IronRDP'
    if (Test-Path -LiteralPath (Join-Path $cachedUpstream '.git')) {
        $upstream = $cachedUpstream
    } elseif ($Offline) {
        throw 'オフライン実行には、取得済みのIronRDPソースが必要です。'
    }
    git clone --no-checkout $upstream $vendor
    git -C $vendor checkout --detach $revision
}
if ((git -C $vendor rev-parse HEAD) -ne $revision -or
    (git -C $vendor diff --name-only -- . ':!Cargo.lock')) {
    throw 'IronRDPのソースが固定リビジョンと一致しません。'
}

$package = Join-Path $vendor 'crates/rdpmanager-dual-monitor'
New-Item -ItemType Directory -Force -Path (Join-Path $package 'src'),$OutputDirectory | Out-Null
Copy-Item -LiteralPath (Join-Path $source 'Cargo.toml') -Destination $package
Copy-Item -LiteralPath (Join-Path $source 'main.rs'),(Join-Path $source 'clipboard.rs') -Destination (Join-Path $package 'src')
$flags = @()
$profile = 'debug'
if (!$DebugBuild) {
    $flags += '--release'
    $profile = 'release'
}
if ($Offline) { $flags += '--offline' }
$architecture = 'x86_64-pc-windows-msvc'
$crt = 'target.x86_64-pc-windows-msvc.rustflags=["-Ctarget-feature=+crt-static"]'
cargo build --manifest-path (Join-Path $vendor 'Cargo.toml') --target $architecture --config $crt -p rdpmanager-dual-monitor @flags
$target = if ($env:CARGO_TARGET_DIR) { $env:CARGO_TARGET_DIR } else { Join-Path $vendor 'target' }
$binary = Join-Path $target "$architecture/$profile/rdpmanager-dual-monitor.exe"
Copy-Item -LiteralPath $binary -Destination (Join-Path $OutputDirectory 'RdpManager.DualMonitor.exe')
Copy-Item -LiteralPath (Join-Path $vendor 'LICENSE-MIT') -Destination (Join-Path $OutputDirectory 'IronRDP-LICENSE-MIT')
Copy-Item -LiteralPath (Join-Path $vendor 'LICENSE-APACHE') -Destination (Join-Path $OutputDirectory 'IronRDP-LICENSE-APACHE')
