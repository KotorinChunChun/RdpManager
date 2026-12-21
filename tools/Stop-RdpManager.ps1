#Requires -Version 7.0
[CmdletBinding()]
param([switch]$Test, [switch]$DisconnectAll)

$ErrorActionPreference = 'Stop'
$tool = if ($Test) { 'rdp-manager-test' } else { 'rdp-manager' }
$name = 'KotorinToys.' + [Security.Principal.WindowsIdentity]::GetCurrent().User.Value + '.' + $tool

function Invoke-ManagerCommand([string]$Request) {
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', $name, [IO.Pipes.PipeDirection]::InOut,
        [IO.Pipes.PipeOptions]::CurrentUserOnly)
    try {
        $pipe.Connect(3000)
        $writer = [IO.StreamWriter]::new($pipe)
        $writer.WriteLine($Request)
        $writer.Flush()
        $reader = [IO.StreamReader]::new($pipe)
        $reader.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(4)).GetAwaiter().GetResult() | ConvertFrom-Json
    } finally {
        $pipe.Dispose()
    }
}

$status = Invoke-ManagerCommand 'status'
$process = Get-Process -Id $status.pid
if (!$status.ready -or $process.ProcessName -ne 'RdpManager' -or $process.SessionId -ne (Get-Process -Id $PID).SessionId) {
    throw '対象プロセスを確認できません。'
}
$command = if ($DisconnectAll) { 'disconnect-and-exit' } else { 'stop' }
$response = Invoke-ManagerCommand (@{ command = $command; expectedPid = $process.Id } | ConvertTo-Json -Compress)
if ($response.pid -ne $process.Id -or $response.result -ne 'accepted') {
    throw "終了要求が拒否されました。$($response.detail)"
}
if (!$process.WaitForExit(60000)) { throw '終了を確認できません。強制終了は行っていません。' }
"終了を確認しました。$tool PID $($process.Id)"
