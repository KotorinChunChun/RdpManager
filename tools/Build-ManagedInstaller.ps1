param(
    [Parameter(Mandatory)][string]$KotorinToysRoot,
    [string]$InnoCompiler
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$hostRoot = (Resolve-Path -LiteralPath $KotorinToysRoot).Path
$definition = Get-Content -LiteralPath (Join-Path $root 'tool.json') -Raw | ConvertFrom-Json
$project = Join-Path $root 'src/RdpManager/RdpManager.csproj'
$projectVersion = ([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
if ($definition.name -ne 'RdpManager' -or $definition.appId -ne 'KotorinToys.RdpManager' -or
    $definition.distributionStatus -ne 'published' -or $projectVersion -ne $definition.version -or
    $projectVersion -notmatch '^\d+\.\d+\.\d+$') {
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
$maintenance = Join-Path $hostRoot 'src/KotorinToys.Maintenance/KotorinToys.Maintenance.csproj'
New-Item -ItemType Directory -Path $output,$payload | Out-Null

$publishArgs = @('-c','Release','-r','win-x64','--self-contained','false',
    '-p:DebugType=None','-p:DebugSymbols=false','--nologo','-warnaserror')
dotnet publish $project @publishArgs -o $payload
if ($LASTEXITCODE -ne 0) { throw 'RdpManager の発行に失敗しました。' }
dotnet publish $maintenance @publishArgs --artifacts-path (Join-Path $output 'build') -o (Join-Path $payload 'maintenance')
if ($LASTEXITCODE -ne 0) { throw '共通メンテナンスの発行に失敗しました。' }
foreach ($target in @(
    @{ File = 'RdpManager.runtimeconfig.json'; Framework = 'Microsoft.WindowsDesktop.App' },
    @{ File = 'maintenance/KotorinToys.Maintenance.runtimeconfig.json'; Framework = 'Microsoft.NETCore.App' }
)) {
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
Copy-Item -LiteralPath (Join-Path $root 'tool.json'),(Join-Path $root 'README.md'),(Join-Path $root 'LICENSE'),
    (Join-Path $root 'src/RdpManager/Integration/KotorinToys-LICENSE') -Destination $payload
New-Item -ItemType Directory -Path (Join-Path $payload 'docs') | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'docs/user-guide.md') -Destination (Join-Path $payload 'docs')
$exe = Get-Item -LiteralPath (Join-Path $payload 'RdpManager.exe')
$version = $exe.VersionInfo
if ($version.ProductName -ne 'RdpManager' -or
    "$($version.FileMajorPart).$($version.FileMinorPart).$($version.FileBuildPart)" -ne $projectVersion) {
    throw 'EXEの製品識別またはバージョンが一致しません。'
}
& (Join-Path $hostRoot 'dev/scripts/test-public-payload-security.ps1') -Payload $payload `
    -ReportDirectory (Join-Path $hostRoot "dev/history/v$projectVersion/logs/$runId")
& $compiler '--quiet-progress' '--define=ProductName=RdpManager' "--define=ProductAppId=$($definition.appId)" `
    "--define=ProductVersion=$projectVersion" "--define=Payload=$payload" "--define=OutputDirectory=$output" `
    "--define=SharedProductInstaller=$(Join-Path $hostRoot 'installers/product.iss')" `
    (Join-Path $PSScriptRoot 'RdpManagerSetup.iss')
if ($LASTEXITCODE -ne 0) { throw 'セットアップの生成に失敗しました。' }

$file = "RdpManager-$projectVersion-setup.exe"
$hash = (Get-FileHash -LiteralPath (Join-Path $output $file)).Hash.ToLowerInvariant()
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
"$hash  $file" | Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS') -Encoding ascii
Write-Output $output
