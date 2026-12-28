#requires -Version 5.1
<#
.SYNOPSIS
接続先または接続元で、サインイン障害前後の時系列をローカルに表示します。
.EXAMPLE
.\Get-RdpSessionEvidence.ps1 -Role Server -Hours 24
.EXAMPLE
.\Get-RdpSessionEvidence.ps1 -Role Client -Hours 24
.NOTES
Windows の監査設定を変更しません。イベント本文、資格情報、端末名、IP、利用者名は出しません。
同一実行内だけの P 番号は登録単位です。接続先のセッション番号とは別です。
#>
[CmdletBinding()]
param(
    [ValidateSet('Server','Client')][string] $Role = 'Server',
    [ValidateRange(1,168)][int] $Hours = 24,
    [datetime] $Until = (Get-Date)
)

$since = $Until.AddHours(-$Hours)
$limit = 2000
$stamp = 'yyyy-MM-ddTHH:mm:ss.fffzzz'
$rows = [System.Collections.Generic.List[string]]::new()

function Read-RdpEvents {
    param([string] $Channel, [string] $Name, [int[]] $Ids)
    $query = @{ LogName = $Channel; StartTime = $since; EndTime = $Until }
    if ($Ids) { $query.Id = $Ids }
    try {
        $records = @(Get-WinEvent -FilterHashtable $query -MaxEvents ($limit + 1) -ErrorAction Stop)
    }
    catch {
        if ($_.FullyQualifiedErrorId -like 'NoMatchingEventsFound*') { "# $Name no records" }
        elseif ($_.Exception -is [UnauthorizedAccessException]) { "# $Name access denied" }
        else { "# $Name unavailable" }
        return
    }
    if ($records.Count -gt $limit) { "# $Name latest $limit only. Narrow the time range." }
    $skipped = 0
    foreach ($event in ($records | Select-Object -First $limit)) {
        try {
            # Read only numeric fields in the event payload. Never use the rendered message.
            $xml = [xml]$event.ToXml()
            $fields = @()
            if ($Name -eq 'Application') {
                # Only report known sign-in/desktop components, never paths or crash reports.
                if ($event.ProviderName -in @('Microsoft-Windows-Winlogon','Winlogon')) {
                    $fields += 'Winlogon'
                } elseif ($event.Id -in @(1000,1002)) {
                    $app = $xml.SelectSingleNode("//*[local-name()='EventData']/*[local-name()='Data'][1]")
                    if (!$app -or $app.InnerText -notmatch '\A(LogonUI|winlogon|dwm|rdpclip|userinit|rdpinit|explorer)\.exe\z') { continue }
                    $fields += $Matches[1]
                } else { continue }
            }
            foreach ($node in $xml.SelectNodes("//*[local-name()='EventData' or local-name()='UserData']//*[not(*)]")) {
                $key = if ($node.LocalName -eq 'Data') { $node.GetAttribute('Name') } else { $node.LocalName }
                if ($key -in @('SessionID','Session','Reason','ReasonCode','LogonType','Status','SubStatus','ErrorCode','Result','BugcheckCode') -and
                    $node.InnerText -match '\A(?:0x[0-9a-f]{1,16}|-?[0-9]{1,12})\z') {
                    $fields += "$key=$($node.InnerText)"
                }
            }
            $rows.Add(("{0} {1} {2} {3}" -f $event.TimeCreated.ToString($stamp),$Name,[int]$event.Id,($fields -join ' ')).TrimEnd())
        }
        catch { $skipped++ }
    }
    if ($skipped) { "# $Name unreadable=$skipped" }
}

"# $Role $($since.ToString($stamp)) .. $($Until.ToString($stamp))"
if ($Role -eq 'Server') {
    Read-RdpEvents 'Microsoft-Windows-TerminalServices-LocalSessionManager/Operational' 'LSM'
    Read-RdpEvents 'Microsoft-Windows-TerminalServices-RemoteConnectionManager/Operational' 'RCM'
    Read-RdpEvents 'Microsoft-Windows-RemoteDesktopServices-RdpCoreTS/Operational' 'RdpCoreTS'
    Read-RdpEvents 'Microsoft-Windows-Winlogon/Operational' 'Winlogon'
    Read-RdpEvents 'Security' 'Security' @(4625,4740,4778,4779,4800,4801)
    Read-RdpEvents 'Application' 'Application' @(1000,1002,6000,6001,6005,6006)
    Read-RdpEvents 'System' 'System' @(41,1074,4101,6005,6006,6008)
} else {
    Read-RdpEvents 'Microsoft-Windows-TerminalServices-RDPClient/Operational' 'RDPClient'
    $path = Join-Path $env:LOCALAPPDATA 'RdpManager\connection-history.json'
    $names = @('接続を開始','ログオン成功','自動再接続','設定変更で再接続','切断','認証失敗','通信断',
               '接続先の再起動','接続中断','接続失敗','再起動後の接続待ち終了','アカウントロック','自動再接続を中止','手元から切断')
    $aliases = @{}
    try {
        $entries = Get-Content -LiteralPath $path -Encoding UTF8 -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
        foreach ($entry in $entries) {
            if ($entry.Action -isnot [string] -or $entry.Action -cnotin $names) { continue }
            $when = ([datetimeoffset]$entry.When).LocalDateTime
            if ($when -lt $since -or $when -gt $Until) { continue }
            $id = [guid]$entry.ProfileId
            if (!$aliases.ContainsKey($id)) { $aliases[$id] = $aliases.Count + 1 }
            $detail = ''
            if ($entry.Detail -is [string] -and $entry.Detail -match '\bRDP (-?[0-9]{1,10}/-?[0-9]{1,10})(?![0-9])') {
                $detail = " RDP $($Matches[1])"
            }
            $rows.Add("$($when.ToString($stamp)) RdpManager P$($aliases[$id]) $($entry.Action)$detail")
        }
    }
    catch { '# RdpManager history missing, unreadable or incomplete' }
}
if ($rows.Count -eq 0) { '# No matching entries. Check the time range, permissions and log retention.' }
$rows | Sort-Object
