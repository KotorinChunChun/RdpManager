param(
    [Parameter(Mandatory)][string]$KotorinToysRoot,
    [Parameter(Mandatory)][string]$InnoCompiler,
    [string]$DotNetPath = 'C:/Program Files/dotnet/dotnet.exe'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = Split-Path -Parent $PSScriptRoot
$hostRoot = (Resolve-Path -LiteralPath $KotorinToysRoot).Path
$compiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
$oldVersion = '0.1.5'
$version = ([xml](Get-Content "$root/src/RdpManager/RdpManager.csproj" -Raw)).Project.PropertyGroup.Version
$runId = [guid]::NewGuid().ToString('N').Substring(0, 10)
$run = Join-Path $root "dev/history/v$version/logs/setup-lifecycle-$runId"
$target = Join-Path $run 'registered'
$product = "RdpLifecycleProbe$runId"
$appId = "KotorinToys.$product"
$id = $product.ToLowerInvariant()
$exe = Join-Path $target "$product.exe"
$uninstallKey = "HKCU:/Software/Microsoft/Windows/CurrentVersion/Uninstall/$($appId)_is1"
$fixtureShortcut = Join-Path ([Environment]::GetFolderPath('Programs')) "$product.lnk"
New-Item -ItemType Directory -Path $run | Out-Null
"ログ保存先 $run"

function Require($condition, [string]$reason) {
    if (!$condition) { throw $reason }
}

function Publish([string]$project, [string]$label, [string]$payload, [string[]]$properties = @()) {
    $arguments = @('publish',$project,'-c','Release','-r','win-x64','--self-contained','false','--nologo',
        '-warnaserror','-p:UseSharedCompilation=false','-p:NuGetAudit=false','-p:AppHostDotNetSearch=Global',
        '--artifacts-path',(Join-Path $run $label),'-o',$payload) + $properties
    & $DotNetPath @arguments *> (Join-Path $run "build-$label.log")
}

function Publish-Fixture([string]$number, [string]$payload) {
    Publish "$PSScriptRoot/SetupLifecycleFixture/SetupLifecycleFixture.csproj" "fixture-$number" $payload @(
        "-p:LegacyEndpoint=$legacy","-p:AssemblyName=$product","-p:Product=$product","-p:Version=$number")
    $definition = Get-Content "$root/tool.json" -Raw | ConvertFrom-Json
    $definition.id = $id
    $definition.name = $product
    $definition.version = $number
    $definition.appId = $appId
    $definition.executable = "artifacts/release/v$number/$product.exe"
    $definition.installedExecutable = "$product.exe"
    $definition | ConvertTo-Json -Depth 6 | Set-Content "$payload/tool.json" -Encoding utf8
    Copy-Item -LiteralPath "$run/maintenance" -Destination $payload -Recurse
}

function Build-Setup([string]$script, [string]$payload, [string]$number, [string]$label) {
    $output = Join-Path $run $label
    $arguments = @('--quiet-progress',"--define=ProductName=$product","--define=ProductAppId=$appId",
        "--define=ProductVersion=$number","--define=Payload=$payload","--define=OutputDirectory=$output",
        "--define=SharedProductInstaller=$hostRoot/installers/product.iss",$script)
    & $compiler @arguments *> (Join-Path $run "build-$label.log")
    return Join-Path $output "$product-$number-setup.exe"
}

function Invoke-Setup([string]$file, [string]$case, [string]$directory = $target, [string[]]$ExtraSwitches = @()) {
    $log = Join-Path $run "$case.log"
    $arguments = '/VERYSILENT /SUPPRESSMSGBOXES /SP- /NORESTART /NOICONS /DIR="' + $directory + '" /LOG="' + $log + '"'
    if ($ExtraSwitches.Count) { $arguments += ' ' + ($ExtraSwitches -join ' ') }
    $process = Start-Process -FilePath $file -ArgumentList $arguments -WindowStyle Hidden -PassThru
    try {
        Require ($process.WaitForExit(45000)) "$case のセットアップが完了しませんでした"
        return $process.ExitCode
    } finally { $process.Dispose() }
}

function Get-FixtureProcess {
    @(Get-Process -Name $product -ErrorAction SilentlyContinue | Where-Object Path -IEQ $exe)
}

function Request-Status {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', "KotorinToys.$sid.$id", [IO.Pipes.PipeDirection]::InOut)
    try {
        $pipe.Connect(400)
        $writer = [IO.StreamWriter]::new($pipe, [Text.UTF8Encoding]::new($false), 1024, $true)
        $reader = [IO.StreamReader]::new($pipe, [Text.Encoding]::UTF8, $true, 1024, $true)
        try {
            $writer.WriteLine('status')
            $writer.Flush()
            $response = $reader.ReadLineAsync()
            if ($response.Wait(2200) -and $response.Result) { return $response.Result | ConvertFrom-Json }
        } finally { $reader.Dispose(); $writer.Dispose() }
    } catch [TimeoutException] { }
    finally { $pipe.Dispose() }
}

function Wait-Fixture([string]$number, [bool]$visible) {
    for ($attempt = 0; $attempt -lt 24; $attempt++) {
        $answer = Request-Status
        $process = @(Get-FixtureProcess)
        if ($answer.ready -and $answer.protocolVersion -eq 2 -and $process.Count -eq 1 -and
            $answer.pid -eq $process[0].Id -and (($process[0].MainWindowHandle -ne 0) -eq $visible)) {
            $expectedIpc = $number.Split('.')[0..2] -join '.'
            Require ($answer.version -ceq $expectedIpc) '旧IPCフィクスチャの版応答が異なります'
            Require ((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion.Split('+')[0] -ceq $number) '実行ファイルの版が異なります'
            return $process[0]
        }
        Start-Sleep -Milliseconds 200
    }
    throw '検証用アプリが期待した状態で応答しませんでした'
}

function Start-Fixture([bool]$visible) {
    if ($visible) { Start-Process -FilePath $exe -WindowStyle Normal }
    else { Start-Process -FilePath $exe -ArgumentList '--startup' -WindowStyle Hidden }
    Wait-Fixture $oldVersion $visible
}

function Stop-Fixture {
    if (@(Get-FixtureProcess).Count -eq 0) { return }
    Set-Content -LiteralPath "$target/mode.txt" -Value ''
    & "$target/maintenance/KotorinToys.Maintenance.exe" --product $product --root $target --operation update | Out-Null
}

function Reset-Fixture([string]$case) {
    Stop-Fixture
    Require ((Invoke-Setup $initial "initial-$case") -eq 0) "旧版を隔離導入できません [$case]"
    Require ((Get-ItemPropertyValue -LiteralPath $uninstallKey -Name DisplayVersion) -ceq $oldVersion) '旧版の登録を確認できません'
    Set-Content -LiteralPath "$target/mode.txt" -Value ''
    Set-Content -LiteralPath "$target/launches.txt" -Value '' -NoNewline
}

function Count-Launches {
    @(Get-Content -LiteralPath "$target/launches.txt" | Where-Object { $_ }).Count
}

function Check-Data {
    foreach ($file in $fingerprints.Keys) {
        Require ((Get-FileHash -LiteralPath $file).Hash -ceq $fingerprints[$file]) '設定・接続先・履歴が変更されました'
    }
}

$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
Require (!(Test-Path -LiteralPath $uninstallKey) -and !(Test-Path -LiteralPath $fixtureShortcut)) '試験用の製品IDが既に使われています'
$legacy = Join-Path $run 'LegacyManagementEndpoint.cs'
git -C $root show refs/tags/v0.1.5:src/RdpManager/Integration/ManagementEndpoint.cs | Set-Content -LiteralPath $legacy -Encoding utf8
Publish "$hostRoot/src/KotorinToys.Maintenance/KotorinToys.Maintenance.csproj" 'maintenance-obj' "$run/maintenance"
Publish "$root/src/RdpManager.SetupLifecycle/RdpManager.SetupLifecycle.csproj" 'lifecycle-obj' "$run/maintenance"
$first = Join-Path $run 'payload-old'
$second = Join-Path $run 'payload-new'
Publish-Fixture $oldVersion $first
Publish-Fixture $version $second
$initial = Build-Setup "$hostRoot/installers/product.iss" $first $oldVersion 'initial'
$updated = Build-Setup "$root/tools/RdpManagerSetup.iss" $second $version 'updated'
# .NETの導入経路は使わない。万一既存ランタイムが見つからなくても、ハッシュ照合で停止する。
$runtimeFixture = Join-Path $run 'runtime-fixture.bin'
'fixture' | Set-Content -LiteralPath $runtimeFixture -Encoding ascii
$standardHash = (Get-FileHash -LiteralPath $updated).Hash
$fullOutput = Join-Path $run 'full'
$fullArguments = @('--quiet-progress',"--define=ProductVersion=$version","--define=OutputDirectory=$fullOutput",
    "--define=RuntimeInstaller=$runtimeFixture",('--define=RuntimeSha256=' + ('0' * 64)),
    "--define=StandardInstaller=$updated","--define=StandardSha256=$standardHash","$root/tools/RdpManagerFullSetup.iss")
& $compiler @fullArguments *> (Join-Path $run 'build-full.log')
$full = Join-Path $fullOutput "RdpManager-$version-setup-full.exe"
$failureScript = Join-Path $run 'InstallFailure.iss'
@"
#include "$root/tools/RdpManagerSetup.iss"
[Code]
<event('CurStepChanged')>
procedure BlockUpdate(Step: TSetupStep);
begin
  if Step = ssInstall then RaiseException('fixture failure before copying');
end;
"@ | Set-Content -LiteralPath $failureScript -Encoding utf8
$failed = Build-Setup $failureScript $second $version 'failed'

try {
    Reset-Fixture 'stopped'
    $fingerprints = @{}
    foreach ($name in 'profiles.json','connection-history.json','workspace-layout.json') {
        $file = Join-Path $target $name
        '{"fixture":"example.invalid"}' | Set-Content -LiteralPath $file -Encoding utf8
        $fingerprints[$file] = (Get-FileHash -LiteralPath $file).Hash
    }
    Require ((Invoke-Setup $updated 'stopped') -eq 0) '停止中の更新に失敗しました'
    Require (@(Get-FixtureProcess).Count -eq 0 -and (Count-Launches) -eq 0) '停止中のアプリが起動しました'
    Check-Data
    'PASS stopped / no launch'

    foreach ($visible in $true,$false) {
        $case = if ($visible) { 'visible' } else { 'hidden' }
        Reset-Fixture $case
        Set-Content -LiteralPath "$target/mode.txt" -Value delay
        $previous = Start-Fixture $visible
        $unrelated = if ($visible) { @('/LIFECYCLETEST=/NORESTARTAPPLICATIONS', '/NORESTARTAPPLICATIONS=0') } else { @() }
        Require ((Invoke-Setup $updated $case -ExtraSwitches $unrelated) -eq 0 -and $previous.HasExited) "正常終了を確認できません [$case]"
        $new = Wait-Fixture $version $visible
        Require ($new.Id -ne $previous.Id -and (Count-Launches) -eq 2) "更新後に1回だけ再起動できません [$case]"
        Check-Data
        "PASS $case / exit then one restart"
    }

    foreach ($mode in 'active','cancel-close') {
        Reset-Fixture $mode
        Set-Content -LiteralPath "$target/mode.txt" -Value $mode
        $previous = Start-Fixture $false
        $oldHash = (Get-FileHash -LiteralPath $exe).Hash
        Require ((Invoke-Setup $updated $mode) -ne 0 -and !$previous.HasExited) "終了拒否を越えて更新しました [$mode]"
        Require ((Get-FileHash -LiteralPath $exe).Hash -ceq $oldHash -and (Count-Launches) -eq 1) "拒否時に導入先または起動数が変化しました [$mode]"
        $log = Get-Content (Join-Path $run "$mode.log") -Raw
        $reason = if ($mode -eq 'active') { '接続中です。切断してから停止してください。' } else { '正常終了をまだ確認できません。' }
        Require ($log.Contains($reason)) "終了を拒否した理由がセットアップログにありません [$mode]"
        Check-Data
        "PASS $mode / reason and old process preserved"
    }

    Reset-Fixture 'wrong-directory'
    $foreign = Join-Path $run 'unregistered'
    New-Item -ItemType Directory $foreign | Out-Null
    Copy-Item -LiteralPath $exe,"$target/tool.json" -Destination $foreign
    $previous = Start-Fixture $false
    Require ((Invoke-Setup $updated 'wrong-directory' $foreign) -ne 0 -and !$previous.HasExited) '別配置の更新で登録済みアプリが停止しました'
    Check-Data
    'PASS wrong installation directory / original process preserved'

    $hostSwitches = @('/RESTARTEXITCODE=3010','/NOCLOSEAPPLICATIONS','/NOFORCECLOSEAPPLICATIONS','/NORESTARTAPPLICATIONS')
    foreach ($testCase in @(
        @{ Name = 'managed-native'; Setup = $updated; Switches = $hostSwitches },
        @{ Name = 'managed-existing'; Setup = $updated; Switches = @('/KOTORINTOYS_MANAGED_UPDATE=1') },
        @{ Name = 'managed-full'; Setup = $full; Switches = $hostSwitches }
    )) {
        $case = $testCase.Name
        Reset-Fixture $case
        $previous = Start-Fixture $false
        Require ((Invoke-Setup $testCase.Setup $case -ExtraSwitches $testCase.Switches) -eq 0 -and $previous.HasExited) "管理経由の更新に失敗しました [$case]"
        Require ((Get-ItemPropertyValue -LiteralPath $uninstallKey -Name DisplayVersion) -ceq $version) "更新後の版が一致しません [$case]"
        Require (@(Get-FixtureProcess).Count -eq 0 -and (Count-Launches) -eq 1) "管理経由でセットアップが再起動しました [$case]"
        Check-Data
        "PASS $case / restart belongs to caller"
    }

    Reset-Fixture 'failed'
    $previous = Start-Fixture $false
    Require ((Invoke-Setup $failed 'failed') -ne 0 -and $previous.HasExited) '置換前の失敗を確認できません'
    Require (@(Get-FixtureProcess).Count -eq 0 -and (Count-Launches) -eq 1) '失敗後に再起動しました'
    Check-Data
    'PASS failure after stop / no restart'
} finally {
    Stop-Fixture
    if (Test-Path -LiteralPath $fixtureShortcut) { Remove-Item -LiteralPath $fixtureShortcut }
    if (Test-Path -LiteralPath $uninstallKey) {
        $registered = Get-ItemPropertyValue -LiteralPath $uninstallKey -Name InstallLocation
        if ([IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath($registered)) -ieq [IO.Path]::GetFullPath($target)) {
            Remove-Item -LiteralPath $uninstallKey
        }
    }
}
