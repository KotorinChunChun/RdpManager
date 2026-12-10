[CmdletBinding(DefaultParameterSetName = 'Managed')]
param(
    [Parameter(Mandatory)][string]$KotorinToysRoot,
    # Stable は GitHub の通常リリース、Development はプレリリースから自己更新する。公開時の区分と必ずそろえる。
    [Parameter(Mandatory, ParameterSetName = 'Managed')][ValidateSet('Stable', 'Development')][string]$Channel,
    [string]$InnoCompiler,
    [Parameter(ParameterSetName = 'Managed')][switch]$Portable,
    [Parameter(ParameterSetName = 'Managed')][switch]$Full,
    [Parameter(Mandatory, ParameterSetName = 'Lite')][switch]$Lite
)

$ErrorActionPreference = 'Stop'

function Get-DesktopRuntimeInstaller([string]$Directory) {
    $metadataUrl = 'https://builds.dotnet.microsoft.com/dotnet/release-metadata/10.0/releases.json'
    $metadata = Invoke-RestMethod -Uri $metadataUrl -TimeoutSec 30
    $latest = $metadata.'latest-runtime'
    $runtime = @($metadata.releases.windowsdesktop | Where-Object version -CEQ $latest)
    $asset = @($runtime.files | Where-Object { $_.rid -ceq 'win-x64' -and $_.name -ceq 'windowsdesktop-runtime-win-x64.exe' })
    $name = "windowsdesktop-runtime-$latest-win-x64.exe"
    $url = "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/$latest/$name"
    if ($latest -notmatch '^10\.0\.\d+$' -or $runtime.Count -ne 1 -or $asset.Count -ne 1 -or
        $asset[0].url -cne $url -or $asset[0].hash -notmatch '^[0-9a-f]{128}$') {
        throw 'Microsoft の配布メタデータを照合できません。'
    }

    $path = Join-Path $Directory $name
    Invoke-WebRequest -Uri $url -OutFile $path -TimeoutSec 120 -MaximumRedirection 0
    $hash = (Get-FileHash -LiteralPath $path -Algorithm SHA512).Hash.ToLowerInvariant()
    $signature = Get-AuthenticodeSignature -LiteralPath $path
    if ($hash -cne $asset[0].hash -or $signature.Status -ne 'Valid' -or
        $signature.SignerCertificate.GetNameInfo([Security.Cryptography.X509Certificates.X509NameType]::SimpleName, $false) -cne '.NET' -or
        $signature.SignerCertificate.Subject -notmatch '(?:^|,\s*)O=Microsoft Corporation(?:,|$)') {
        throw '公式 .NET インストーラーの SHA-512 または署名を確認できません。'
    }
    [ordered]@{ version=$latest; url=$url; sha512=$hash; publisher='Microsoft Corporation' } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $Directory 'desktop-runtime.json') -Encoding utf8
    return $path
}

$root = Split-Path -Parent $PSScriptRoot
$hostRoot = (Resolve-Path -LiteralPath $KotorinToysRoot).Path
. (Join-Path $hostRoot 'dev/scripts/distribution-products.ps1')
$definition = Get-Content -LiteralPath (Join-Path $root 'tool.json') -Raw | ConvertFrom-Json
$project = Join-Path $root 'src/RdpManager/RdpManager.csproj'
$projectVersion = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
$parsed = $null
if (!(Test-ToolReleaseVersion $projectVersion) -or ![version]::TryParse($projectVersion, [ref]$parsed) -or
    $parsed.ToString() -cne $projectVersion -or $parsed.Major -gt 65535 -or
    $parsed.Minor -gt 65535 -or $parsed.Build -gt 65535) {
    throw '配布版は Windows のファイル版に収まる X.Y.Z または X.Y.Z.N（N は 1～65535）で指定してください。'
}
if ($definition.id -cne 'rdp-manager' -or $definition.name -cne 'RdpManager' -or
    $definition.appId -cne 'KotorinToys.RdpManager' -or $definition.distributionStatus -cne 'published' -or
    $definition.version -cne $projectVersion -or $definition.installedExecutable -cne 'RdpManager.exe' -or
    $definition.executable -cne "artifacts/release/v$projectVersion/RdpManager.exe") {
    throw '製品識別またはバージョンが一致しません。'
}
if (-not $InnoCompiler) {
    & (Join-Path $hostRoot 'dev/scripts/prepare-inno.ps1')
    $InnoCompiler = Join-Path $hostRoot 'artifacts/dependencies/inno-7.1.0/ISCC.exe'
}
$compiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
if ((Get-FileHash -LiteralPath $compiler).Hash -ne 'D06EBD38F38E3CEE60A3C50CC45BD449D77E0BC6A5CABC607EA9886808E4DE1A') {
    throw 'Inno Setup 7.1.0 のコンパイラーが固定ハッシュと一致しません。'
}
$runId = 'rdpmanager-' + [Guid]::NewGuid().ToString('N')
$output = Join-Path $root "dev/history/v$projectVersion/logs/$runId"
$payload = Join-Path $hostRoot "artifacts/packages/$runId"
$lifecycle = Join-Path $root 'src/RdpManager.SetupLifecycle/RdpManager.SetupLifecycle.csproj'
$maintenance = Join-Path $hostRoot 'src/KotorinToys.Maintenance/KotorinToys.Maintenance.csproj'
New-Item -ItemType Directory -Path $output,$payload | Out-Null

$publishArgs = @('-c','Release','-r','win-x64','--self-contained','false',
    '-p:DebugType=None','-p:DebugSymbols=false','--nologo','-warnaserror')
dotnet publish $project @publishArgs "-p:RdpManagerReleaseChannel=$Channel" -o $payload
if ($LASTEXITCODE -ne 0) { throw 'RdpManager の発行に失敗しました。' }
$runtimeTargets = @(@{ File = 'RdpManager.runtimeconfig.json'; Framework = 'Microsoft.WindowsDesktop.App' })
if (!$Lite) {
    dotnet publish $maintenance @publishArgs -p:AppHostDotNetSearch=Global --artifacts-path (Join-Path $output 'build') -o (Join-Path $payload 'maintenance')
    if ($LASTEXITCODE -ne 0) { throw '共通メンテナンスの発行に失敗しました。' }
    dotnet publish $lifecycle @publishArgs --artifacts-path (Join-Path $output 'build') -o (Join-Path $payload 'maintenance')
    if ($LASTEXITCODE -ne 0) { throw '単体セットアップの更新補助の発行に失敗しました。' }
    $runtimeTargets += @{ File = 'maintenance/KotorinToys.Maintenance.runtimeconfig.json'; Framework = 'Microsoft.NETCore.App' },
        @{ File = 'maintenance/RdpManager.SetupLifecycle.runtimeconfig.json'; Framework = 'Microsoft.NETCore.App' }
}
foreach ($target in $runtimeTargets) {
    $options = (Get-Content -LiteralPath (Join-Path $payload $target.File) -Raw | ConvertFrom-Json).runtimeOptions
    $frameworks = @($options.framework) + @($options.frameworks)
    if ($options.includedFrameworks -or $options.tfm -ne 'net10.0' -or
        !($frameworks | Where-Object { $_.name -eq $target.Framework -and $_.version -eq '10.0.0' })) {
        throw ".NET 10 のフレームワーク依存発行を確認できません。$($target.File)"
    }
}
$runtimeFiles = 'dotnet.exe','hostfxr.dll','hostpolicy.dll','coreclr.dll','clrjit.dll',
    'System.Private.CoreLib.dll','System.Windows.Forms.dll','PresentationFramework.dll'
if (Get-ChildItem -LiteralPath $payload -File -Recurse | Where-Object Name -In $runtimeFiles) {
    throw '発行先に .NET ランタイムのファイルが含まれています。'
}
& (Join-Path $PSScriptRoot 'Build-RemoteAudio.ps1') -OutputDirectory $payload | Out-Null
& (Join-Path $PSScriptRoot 'Build-DualMonitor.ps1') -OutputDirectory $payload
if (!$Lite) {
    Copy-Item -LiteralPath (Join-Path $root 'tool.json') -Destination $payload
}
Copy-Item -LiteralPath (Join-Path $root 'README.md'),(Join-Path $root 'LICENSE'),
    (Join-Path $root 'src/RdpManager/Integration/KotorinToys-LICENSE') -Destination $payload
New-Item -ItemType Directory -Path (Join-Path $payload 'docs') | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'docs/user-guide.md') -Destination (Join-Path $payload 'docs')
$exe = Get-Item -LiteralPath (Join-Path $payload 'RdpManager.exe')
$version = $exe.VersionInfo
if ($version.ProductName -cne 'RdpManager' -or (Get-ToolFileVersionText $version) -cne $projectVersion -or
    ($version.ProductVersion -split '\+', 2)[0] -cne $projectVersion) {
    throw 'EXEの製品識別またはバージョンが一致しません。'
}
& (Join-Path $hostRoot 'dev/scripts/test-public-payload-security.ps1') -Payload $payload `
    -ReportDirectory (Join-Path $hostRoot "dev/history/v$projectVersion/logs/$runId")
$installerArgs = @('--quiet-progress', "--define=ProductVersion=$projectVersion",
    "--define=Payload=$payload", "--define=OutputDirectory=$output")
if ($Lite) {
    $file = "RdpManager-$projectVersion-setup-lite.exe"
    & $compiler @installerArgs (Join-Path $PSScriptRoot 'RdpManagerLiteSetup.iss')
}
else {
    $file = "RdpManager-$projectVersion-setup.exe"
    & $compiler @installerArgs '--define=ProductName=RdpManager' "--define=ProductAppId=$($definition.appId)" `
        "--define=SharedProductInstaller=$(Join-Path $hostRoot 'installers/product.iss')" `
        (Join-Path $PSScriptRoot 'RdpManagerSetup.iss')
}
if ($LASTEXITCODE -ne 0) { throw 'セットアップの生成に失敗しました。' }
$standard = Join-Path $output $file
$hash = (Get-FileHash -LiteralPath $standard).Hash.ToLowerInvariant()
$packageFiles = @($file)
if ($Portable) {
    $zip = "RdpManager-$projectVersion-win-x64.zip"
    $portableFiles = Get-ChildItem -LiteralPath $payload | Where-Object Name -ne 'maintenance'
    Compress-Archive -LiteralPath $portableFiles.FullName -DestinationPath (Join-Path $output $zip)
    $packageFiles += $zip
}

if ($Full) {
    $runtimeDirectory = Join-Path $output 'runtime'
    New-Item -ItemType Directory -Path $runtimeDirectory | Out-Null
    $runtimeInstaller = Get-DesktopRuntimeInstaller $runtimeDirectory
    $runtimeHash = (Get-FileHash -LiteralPath $runtimeInstaller).Hash.ToLowerInvariant()
    & $compiler '--quiet-progress' "--define=ProductVersion=$projectVersion" "--define=OutputDirectory=$output" `
        "--define=RuntimeInstaller=$runtimeInstaller" "--define=RuntimeSha256=$runtimeHash" `
        "--define=StandardInstaller=$standard" "--define=StandardSha256=$hash" `
        (Join-Path $PSScriptRoot 'RdpManagerFullSetup.iss')
    if ($LASTEXITCODE -ne 0) { throw 'Full セットアップの生成に失敗しました。' }
    $packageFiles += "RdpManager-$projectVersion-setup-full.exe"
}

foreach ($name in $packageFiles | Where-Object { $_ -like '*.exe' }) {
    $setupVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $output $name))
    # Inno はバージョンリソースの表示文字列を空白で埋める。
    if ((Get-ToolFileVersionText $setupVersion) -cne $projectVersion -or
        ([string]$setupVersion.ProductVersion).TrimEnd(' ') -cne $projectVersion) {
        throw "セットアップのファイル版または製品版が一致しません。$name"
    }
}

if (!$Lite) {
    $package = [ordered]@{
        id = $definition.id
        name = $definition.name
        version = $projectVersion
        appId = $definition.appId
        file = $file
        sha256 = $hash
        signature = 'unsigned-public-build'
    }
    [ordered]@{schemaVersion=1;distributionStatus='published';packages=@($package)} |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $output 'RdpManager-packages.json') -Encoding utf8
}
$checksums = foreach ($name in $packageFiles) {
    $checksum = (Get-FileHash -LiteralPath (Join-Path $output $name)).Hash.ToLowerInvariant()
    "$checksum  $name"
}
$checksums | Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS') -Encoding ascii
Write-Output $output
