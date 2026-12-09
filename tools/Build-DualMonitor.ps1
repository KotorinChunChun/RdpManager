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
# The vendored checkout can be owned by another local account (for example a sandbox). Trust only that folder,
# only for this script, instead of changing the user's global Git configuration.
function VendorGit {
    $trusted = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($vendor).Replace([char]92, [char]47)
    git -c "safe.directory=$trusted" -C $vendor @args
}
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
    VendorGit checkout --detach $revision
}
if ((VendorGit rev-parse HEAD) -ne $revision -or
    (VendorGit diff --name-only -- . ':!Cargo.lock')) {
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
$previousCMake = $env:CMAKE
$previousCompilerFlags = $env:_CL_
$cmake = $previousCMake
$devShell = $null
$ninjaDirectory = $null
$previousEnvironment = $null
if (!$cmake -and !(Get-Command cmake -ErrorAction SilentlyContinue)) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    if (Test-Path -LiteralPath $vswhere) {
        $vsRoot = & $vswhere -latest -products '*' -property installationPath | Select-Object -First 1
        if ($vsRoot) {
            $cmakeTools = Join-Path $vsRoot 'Common7/IDE/CommonExtensions/Microsoft/CMake'
            $bundledCMake = Join-Path $cmakeTools 'CMake/bin/cmake.exe'
            if (Test-Path -LiteralPath $bundledCMake) { $cmake = $bundledCMake }
            $bundledNinja = Join-Path $cmakeTools 'Ninja/ninja.exe'
            $candidateShell = Join-Path $vsRoot 'Common7/Tools/Launch-VsDevShell.ps1'
            if ($cmake -and !$env:CMAKE_GENERATOR -and (Test-Path -LiteralPath $bundledNinja) -and
                (Test-Path -LiteralPath $candidateShell)) {
                $devShell = $candidateShell
                $ninjaDirectory = Split-Path -Parent $bundledNinja
            }
        }
    }
}
$audioPatch = Join-Path $source 'ironrdp-audio.patch'
VendorGit apply --check $audioPatch
VendorGit apply $audioPatch
try {
    if ($devShell) {
        $previousEnvironment = @{}
        Get-ChildItem Env: | ForEach-Object { $previousEnvironment[$_.Name] = $_.Value }
        & $devShell -Arch amd64 -HostArch amd64 -SkipAutomaticLocation | Out-Null
        $env:Path = "$ninjaDirectory;$env:Path"
        $env:CMAKE_GENERATOR = 'Ninja'
    }
    if ($cmake) { $env:CMAKE = $cmake }
    # Match the C runtime used by Rust's +crt-static, including the bundled Opus library.
    $env:_CL_ = "$previousCompilerFlags /MT".Trim()
    cargo build --manifest-path (Join-Path $vendor 'Cargo.toml') --target $architecture --config $crt -p rdpmanager-dual-monitor @flags
} finally {
    $env:CMAKE = $previousCMake
    $env:_CL_ = $previousCompilerFlags
    if ($previousEnvironment) {
        Get-ChildItem Env: | ForEach-Object {
            if (!$previousEnvironment.ContainsKey($_.Name)) { [Environment]::SetEnvironmentVariable($_.Name, $null) }
        }
        foreach ($setting in $previousEnvironment.GetEnumerator()) {
            [Environment]::SetEnvironmentVariable($setting.Key, $setting.Value)
        }
    }
    VendorGit apply --reverse $audioPatch
}
$target = if ($env:CARGO_TARGET_DIR) { $env:CARGO_TARGET_DIR } else { Join-Path $vendor 'target' }
$binary = Join-Path $target "$architecture/$profile/rdpmanager-dual-monitor.exe"
Copy-Item -LiteralPath $binary -Destination (Join-Path $OutputDirectory 'RdpManager.DualMonitor.exe')
Copy-Item -LiteralPath (Join-Path $vendor 'LICENSE-MIT') -Destination (Join-Path $OutputDirectory 'IronRDP-LICENSE-MIT')
Copy-Item -LiteralPath (Join-Path $vendor 'LICENSE-APACHE') -Destination (Join-Path $OutputDirectory 'IronRDP-LICENSE-APACHE')
