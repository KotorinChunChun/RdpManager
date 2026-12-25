param(
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'
if (-not $OutputDirectory) {
    $project = [xml](Get-Content -Raw (Join-Path $PSScriptRoot '../src/RdpManager/RdpManager.csproj'))
    $version = $project.Project.PropertyGroup.Version
    $OutputDirectory = Join-Path $PSScriptRoot "../artifacts/release/v$version"
}
$compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    $compiler = Join-Path $env:WINDIR 'Microsoft.NET/Framework/v4.0.30319/csc.exe'
}
if (-not (Test-Path -LiteralPath $compiler -PathType Leaf)) {
    throw '.NET Framework 4 の C# コンパイラーが見つかりません。'
}

$sourceDirectory = Join-Path $PSScriptRoot '../src/RdpManager.RemoteAudio'
$sources = @(Get-ChildItem -LiteralPath $sourceDirectory -Filter '*.cs' -File |
    Sort-Object Name | Select-Object -ExpandProperty FullName)
if ($sources.Count -eq 0) {
    throw 'RdpManager.RemoteAudio のソースが見つかりません。'
}

$output = Join-Path ([IO.Path]::GetFullPath($OutputDirectory)) 'RdpManager.RemoteAudio.exe'
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($output)) | Out-Null
& $compiler /nologo /target:exe /platform:anycpu /langversion:5 /utf8output /codepage:65001 /optimize+ /warnaserror+ /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.IO.Compression.dll /reference:System.Core.dll "/out:$output" @sources
if ($LASTEXITCODE -ne 0) {
    throw "RdpManager.RemoteAudio のビルドが失敗しました ($LASTEXITCODE)。"
}

Copy-Item -LiteralPath $output -Destination (Join-Path ([IO.Path]::GetDirectoryName($output)) 'RdpManager.Helper.exe') -Force
$output
