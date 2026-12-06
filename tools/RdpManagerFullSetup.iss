[Setup]
AppName=RdpManager Full
AppVersion={#ProductVersion}
VersionInfoVersion={#ProductVersion}
VersionInfoTextVersion={#ProductVersion}
VersionInfoProductTextVersion={#ProductVersion}
CreateAppDir=no
Uninstallable=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.22000
DisableWelcomePage=yes
DisableFinishedPage=yes
DisableStartupPrompt=yes
OutputDir={#OutputDirectory}
OutputBaseFilename=RdpManager-{#ProductVersion}-setup-full
SetupIconFile=..\src\RdpManager\RdpManager.ico
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Files]
Source: "{#RuntimeInstaller}"; DestName: "desktop-runtime.exe"; Flags: dontcopy
Source: "{#StandardInstaller}"; DestName: "rdpmanager-setup.exe"; Flags: dontcopy

[Code]
#include "DesktopRuntime.iss"
#include "LegacyMsi.iss"
#include "RdpManagerSetupRestart.iss"

function InstallDesktopRuntime: String;
var RuntimeFile: String; Code: Integer;
begin
  Result := '';
  if DesktopRuntimeReady then
  begin
    Log('既存の .NET 10 デスクトップ ランタイムを使用します。');
    Exit;
  end;

  ExtractTemporaryFile('desktop-runtime.exe');
  RuntimeFile := ExpandConstant('{tmp}\desktop-runtime.exe');
  if CompareText(GetSHA256OfFile(RuntimeFile), '{#RuntimeSha256}') <> 0 then
  begin
    Result := '同梱の .NET インストーラーを照合できません。';
    Exit;
  end;
  if not ShellExec('runas', RuntimeFile, '/install /quiet /norestart', ExpandConstant('{tmp}'),
                   SW_SHOWNORMAL, ewWaitUntilTerminated, Code) then
    Result := '.NET の起動に失敗したか、管理者権限の承認が取り消されました。' + SysErrorMessage(Code)
  else if (Code = 3010) or (Code = 1641) then
    Result := 'Windows を再起動してから、セットアップを実行してください。'
  else if Code <> 0 then
    Result := '.NET のインストールに失敗しました。終了コード ' + IntToStr(Code)
  else if not DesktopRuntimeReady then
    Result := '使用できる .NET 10 デスクトップ ランタイムを確認できません。';
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var SetupFile, Args, Dir: String; Code: Integer;
begin
  Result := LegacyMsiMigrationNotice;
  if Result <> '' then
  begin
    Log(Result);
    Exit;
  end;
  Result := InstallDesktopRuntime;
  if Result <> '' then Exit;

  ExtractTemporaryFile('rdpmanager-setup.exe');
  SetupFile := ExpandConstant('{tmp}\rdpmanager-setup.exe');
  if CompareText(GetSHA256OfFile(SetupFile), '{#StandardSha256}') <> 0 then
  begin
    Result := 'RdpManager の同梱セットアップを照合できません。';
    Exit;
  end;
  Args := '/SP- /NORESTART /RESTARTEXITCODE=3010';
  if WizardSilent then Args := Args + ' /VERYSILENT /SUPPRESSMSGBOXES';
  if HasNoRestartApplicationsSwitch then Args := Args + ' /NORESTARTAPPLICATIONS';
  if ExpandConstant('{param:KOTORINTOYS_MANAGED_UPDATE|}') = '1' then
    Args := Args + ' /KOTORINTOYS_MANAGED_UPDATE=1';
  Dir := ExpandConstant('{param:DIR|}');
  if Dir <> '' then Args := Args + ' /DIR=' + AddQuotes(Dir);
  if not ExecAsOriginalUser(SetupFile, Args, ExpandConstant('{tmp}'), SW_SHOWNORMAL,
                            ewWaitUntilTerminated, Code) then
    Result := 'RdpManager のセットアップを起動できません。' + SysErrorMessage(Code)
  else if Code = 3010 then
    Result := 'RdpManager のセットアップを反映するには Windows の再起動が必要です。'
  else if Code <> 0 then
    Result := 'RdpManager の導入は完了しませんでした。終了コード ' + IntToStr(Code);
end;
