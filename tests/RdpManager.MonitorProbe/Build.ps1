param(
    [switch]$Offline,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$scratch = Join-Path $root '.scratch/virtual-monitor-qa'
$vendor = Join-Path $scratch 'IronRDP'
# The vendored checkout can be owned by another local account (for example a sandbox). Trust only that folder,
# only for this script, instead of changing the user's global Git configuration.
function VendorGit {
    $trusted = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($vendor).Replace([char]92, [char]47)
    git -c "safe.directory=$trusted" -C $vendor @args
}
$revision = '1a54d7a66f5f777cd4edcd207af750f42d981ffb'
$patch = Join-Path $PSScriptRoot 'fixture-layout.patch'
if (-not (Test-Path -LiteralPath $vendor)) {
    if ($Offline) {
        throw 'オフライン実行には、取得済みのIronRDPソースとCargoのキャッシュが必要です。'
    }
    git clone --no-checkout https://github.com/Devolutions/IronRDP.git $vendor
    VendorGit checkout --detach $revision
}
if ((VendorGit rev-parse HEAD) -ne $revision) {
    throw '検証用 IronRDP のリビジョンが一致しません。'
}
if (-not (VendorGit diff -- 'crates/ironrdp-acceptor/src/connection.rs')) {
    VendorGit apply $patch
}
VendorGit apply --reverse --check $patch

$package = Join-Path $vendor 'crates/rdpmanager-monitor-probe'
New-Item -ItemType Directory -Force -Path (Join-Path $package 'src') | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Cargo.toml') -Destination $package
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'main.rs'),(Join-Path $root 'src/RdpManager.DualMonitor/clipboard.rs') -Destination (Join-Path $package 'src')

$env:CARGO_HOME = Join-Path $scratch 'cargo'
$target = Join-Path $scratch 'target'
$env:CARGO_TARGET_DIR = $target
$env:CARGO_PROFILE_DEV_DEBUG = '0'
$env:CARGO_NET_GIT_FETCH_WITH_CLI = 'true'
$env:RUSTUP_TOOLCHAIN = 'stable-x86_64-pc-windows-msvc'
$cargoFlags = @()
if ($Offline) { $cargoFlags += '--offline' }

Push-Location -LiteralPath $vendor
try {
    cargo build -p rdpmanager-monitor-probe @cargoFlags
} finally {
    Pop-Location
}
if ($OutputDirectory) {
    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    Copy-Item -LiteralPath (Join-Path $target 'debug/rdpmanager-monitor-probe.exe') -Destination $OutputDirectory
}
