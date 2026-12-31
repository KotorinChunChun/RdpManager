#define ProductMutexes "Local\" + ProductName + ".Catalog,Local\" + ProductName + ".Catalog.Test,Local\" + ProductName + ".LanAdmin,Local\" + ProductName + ".LanAdmin.Test"

[Setup]
AppId={#ProductAppId}
AppName={#ProductName}
AppVersion={#ProductVersion}
DefaultDirName={localappdata}\Programs\{#ProductName}
DefaultGroupName={#ProductName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.22000
AppMutex={#ProductMutexes}
CloseApplications=no
RestartApplications=no
SetupLogging=yes
AllowNoIcons=yes
DisableProgramGroupPage=yes
OutputDir={#OutputDirectory}
OutputBaseFilename={#ProductName}-{#ProductVersion}-setup
VersionInfoVersion={#ProductVersion}
VersionInfoTextVersion={#ProductVersion}
VersionInfoProductTextVersion={#ProductVersion}
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\{#ProductName}.exe,0

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"

[Icons]
Name: "{userprograms}\{#ProductName}"; Filename: "{app}\{#ProductName}.exe"; IconFilename: "{app}\{#ProductName}.exe"; IconIndex: 0

[Run]
Filename: "{app}\{#ProductName}.exe"; Description: "RdpManager を起動する"; Flags: nowait postinstall skipifsilent unchecked

[Code]
#include "DesktopRuntime.iss"
#include "LegacyMsi.iss"

function PrepareToInstall(var NeedsRestart: Boolean): String;
var InstallDir, RegisteredDir: String; HasRegistration: Boolean;
begin
  if CheckForMutexes('{#ProductMutexes}') then
    Result := 'RdpManager が実行中です。通知領域の管理者共有を含め、アプリを終了してからやり直してください。'
  else
    Result := LegacyMsiMigrationNotice;
  if Result = '' then
  begin
    InstallDir := ExpandConstant('{app}');
    HasRegistration := RegQueryStringValue(HKCU64,
      'Software\Microsoft\Windows\CurrentVersion\Uninstall\{#ProductAppId}_is1',
      'InstallLocation', RegisteredDir);
    if HasRegistration and
       (CompareText(RemoveBackslashUnlessRoot(InstallDir), RemoveBackslashUnlessRoot(RegisteredDir)) <> 0) then
      Result := '標準版が別の場所に導入されています。登録済みの導入先を指定してください。' + #13#10 +
        RegisteredDir
    else if FileExists(AddBackslash(InstallDir) + '{#ProductName}.exe') and
       ((not HasRegistration) or (not FileExists(AddBackslash(InstallDir) + 'tool.json'))) then
      Result := '導入先の RdpManager が管理版として登録されていないため更新を中止しました。' + #13#10 +
        'ZIP 版などが入っている場合は別の導入先を選ぶか、既存の導入状態を確認してください。';
  end;
  if Result <> '' then Log(Result);
end;

function InitializeSetup: Boolean;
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

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var Command: String;
begin
  if (CurUninstallStep = usUninstall) and
     RegQueryStringValue(HKCU64, 'Software\Microsoft\Windows\CurrentVersion\Run', 'RdpManager.LanAdmin', Command) and
     (CompareText(Command, '"' + ExpandConstant('{app}\{#ProductName}.exe') + '" --lan-admin-startup') = 0) then
    RegDeleteValue(HKCU64, 'Software\Microsoft\Windows\CurrentVersion\Run', 'RdpManager.LanAdmin');
end;
