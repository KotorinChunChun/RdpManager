#include SharedProductInstaller

[Setup]
VersionInfoVersion={#ProductVersion}
VersionInfoTextVersion={#ProductVersion}
VersionInfoProductTextVersion={#ProductVersion}

[Code]
#include "DesktopRuntime.iss"
#include "LegacyMsi.iss"
#include "RdpManagerSetupLifecycle.iss"

<event('PrepareToInstall')>
function CheckPreviousInstallation(var NeedsRestart: Boolean): String;
begin
  Result := LegacyMsiMigrationNotice;
  if (Result = '') and FileExists(ExpandConstant('{app}\{#ProductName}.exe')) and
     ((not FileExists(ExpandConstant('{app}\tool.json'))) or
      (not RegKeyExists(HKCU64, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#ProductAppId}_is1'))) then
    Result := '導入先の RdpManager が管理版として登録されていないため更新を中止しました。' + #13#10 +
      'ZIP 版などが入っている場合は別の導入先を選ぶか、既存の導入状態を確認してください。';
  if (Result = '') and FileExists(ExpandConstant('{app}\{#ProductName}.exe')) then
    Result := PrepareRdpManagerUpdate;
  if Result <> '' then Log(Result);
end;

<event('InitializeSetup')>
function CheckDesktopRuntime: Boolean;
var MessageText: String;
begin
  Result := DesktopRuntimeReady;
  if not Result then
  begin
    MessageText := 'RdpManager のセットアップには .NET 10 デスクトップ ランタイム（Windows x64）が必要です。' + #13#10 +
      '次のページからインストールして、セットアップをやり直してください。' + #13#10 +
      'https://dotnet.microsoft.com/ja-jp/download/dotnet/10.0';
    Log(MessageText);
    SuppressibleMsgBox(MessageText, mbError, MB_OK, IDOK);
  end;
end;
