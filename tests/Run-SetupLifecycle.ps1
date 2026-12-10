[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PreviousSetup,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$PreviousSha256,
    [Parameter(Mandatory)][string]$UpdatedSetup,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$UpdatedSha256,
    [Parameter(Mandatory)][string]$LogDirectory,
    [Parameter(Mandatory)][switch]$IsolatedUser
)

$ErrorActionPreference = 'Stop'
function Require([bool]$Condition, [string]$Reason) {
    if (!$Condition) { throw $Reason }
}

function Resolve-Setup([string]$Path, [string]$ExpectedHash) {
    $file = Get-Item -LiteralPath $Path
    Require ((Get-FileHash -LiteralPath $file.FullName).Hash -eq $ExpectedHash) "ハッシュが異なります。$($file.Name)"
    $file
}

Require $IsolatedUser.IsPresent '既存のRdpManagerを使用していない隔離環境で実行してください。'
$oldSetup = Resolve-Setup $PreviousSetup $PreviousSha256
$newSetup = Resolve-Setup $UpdatedSetup $UpdatedSha256
$oldVersion = $oldSetup.VersionInfo.ProductVersion.Trim()
$newVersion = $newSetup.VersionInfo.ProductVersion.Trim()
Require (([version]$oldVersion) -lt ([version]$newVersion)) '旧版と候補版を版順に指定してください。'

$install = Join-Path $env:LOCALAPPDATA 'Programs/RdpManager'
$data = Join-Path $env:LOCALAPPDATA 'RdpManager'
$exe = Join-Path $install 'RdpManager.exe'
$link = Join-Path ([Environment]::GetFolderPath('Programs')) 'RdpManager.lnk'
$registry = 'HKCU:/Software/Microsoft/Windows/CurrentVersion/Uninstall/KotorinToys.RdpManager_is1'
foreach ($path in $install, $data, $link, $registry) {
    Require (!(Test-Path -LiteralPath $path)) '対象ユーザーに既存のRdpManagerが見つかりました。'
}
$logRoot = (Resolve-Path -LiteralPath $LogDirectory).Path
$session = (Get-Process -Id $PID).SessionId
function Invoke-Setup($File, [string]$Case) {
    $log = Join-Path $logRoot "$Case.log"
    $arguments = '/VERYSILENT /SUPPRESSMSGBOXES /SP- /NORESTART /LOG="' + $log + '"'
    $process = Start-Process -FilePath $File.FullName -ArgumentList $arguments -PassThru
    try {
        Require ($process.WaitForExit(45000)) "セットアップがタイムアウトしました。$Case"
        $process.ExitCode
    }
    finally { $process.Dispose() }
}

function Check-Install([string]$Version) {
    $record = Get-ItemProperty -LiteralPath $registry
    Require ($record.DisplayVersion -eq $Version) "異なる版が登録されています。$Version"
    Require ($record.InstallLocation.TrimEnd('\') -ieq $install.TrimEnd('\')) '既存の導入先が変わりました。'
    Require ((((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion) -split '\+', 2)[0] -eq $Version) 'EXEのバージョンが異なります。'
}

function Open-Application([string]$Path, [string]$Version) {
    Start-Process -FilePath $Path
    for ($i=0; $i -lt 100; $i++) {
        $windows = @(Get-Process RdpManager -ErrorAction SilentlyContinue | Where-Object {
            $_.SessionId -eq $session -and $_.Path -ieq $exe -and $_.MainWindowHandle -ne 0 -and
                $_.MainWindowTitle.Contains($Version)
        })
        if ($windows.Count -eq 1) { return $windows[0] }
        Start-Sleep -Milliseconds 250
    }
    throw 'RdpManagerのウィンドウが見つかりません。'
}

function Close-Application($Process) {
    Require ($Process.CloseMainWindow() -and $Process.WaitForExit(15000)) '試験用RdpManagerを正常終了できません。'
    $Process.Dispose()
}

Require ((Invoke-Setup $oldSetup 'previous') -eq 0) '旧版の導入に失敗しました。'
Check-Install $oldVersion
New-Item -ItemType Directory -Path $data | Out-Null
$id = [Guid]::NewGuid().ToString()
ConvertTo-Json -InputObject @(@{ id=$id; name='Setup fixture'; host='setup-fixture.invalid' }) |
    Set-Content -LiteralPath (Join-Path $data 'profiles.json') -Encoding utf8
@{ clipboard=3; fullScreenSourceName='Setup fixture'; legacyNestedGroups=@(); checkUpdatesAtStartup=$false } |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $data 'application-settings.json') -Encoding utf8
ConvertTo-Json -InputObject @(@{ profileId=$id; when='2026-12-06T09:00:00+09:00'; action='検証データ'; detail='Setup fixture' }) |
    Set-Content -LiteralPath (Join-Path $data 'connection-history.json') -Encoding utf8

$paths = 'profiles.json','application-settings.json','connection-history.json' | ForEach-Object { Join-Path $data $_ }
$before = @{}
foreach ($path in $paths) { $before[$path] = (Get-FileHash -LiteralPath $path).Hash }
function Check-Data {
    foreach ($path in $paths) {
        Require ((Get-FileHash -LiteralPath $path).Hash -eq $before[$path]) '接続先・共通設定・履歴が変わりました。'
    }
}

$app = Open-Application $exe $oldVersion
Require ((Invoke-Setup $newSetup 'busy') -ne 0 -and !$app.HasExited) '起動中のアプリを保護できません。'
Check-Install $oldVersion
Check-Data
Close-Application $app
'PASS running instance prevents replacement'

Require ((Invoke-Setup $newSetup 'upgrade') -eq 0) '停止後の上書きに失敗しました。'
Check-Install $newVersion
Check-Data
$upgradeLog = Get-Content -LiteralPath (Join-Path $logRoot 'upgrade.log') -Raw
Require ($upgradeLog -notmatch 'Extracting temporary file:.*maintenance|RdpManager\.SetupLifecycle|KotorinToys\.Maintenance') '管理補助を含むセットアップ処理が実行されました。'
Require (Test-Path -LiteralPath (Join-Path $install 'tool.json')) '正式な管理用マニフェストがありません。'
'PASS upgrade uses the original product ID and preserves the profile, settings and history'

$shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($link)
Require ($shortcut.TargetPath -ieq $exe) 'スタートメニューの起動先が異なります。'
Close-Application (Open-Application $link $newVersion)
Close-Application (Open-Application $exe $newVersion)
Check-Data
'PASS Start menu and EXE launches'
