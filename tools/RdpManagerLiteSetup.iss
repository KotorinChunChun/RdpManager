[Setup]
AppId=KotorinToys.RdpManager.Lite
AppName=RdpManager（簡易版）
AppVersion={#ProductVersion}
DefaultDirName={localappdata}\Programs\RdpManagerLite
DisableDirPage=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.22000
AppMutex=Local\RdpManager.Catalog,Local\RdpManager.Catalog.Test
CloseApplications=no
RestartApplications=no
SetupLogging=yes
OutputDir={#OutputDirectory}
OutputBaseFilename=RdpManager-{#ProductVersion}-setup-lite
VersionInfoVersion={#ProductVersion}
VersionInfoTextVersion={#ProductVersion}
VersionInfoProductTextVersion={#ProductVersion}
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
UninstallDisplayIcon={app}\RdpManager.exe,0

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Files]
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"

[Icons]
Name: "{userprograms}\RdpManager（簡易版）"; Filename: "{app}\RdpManager.exe"

[Code]
#include "DesktopRuntime.iss"

function InitializeSetup: Boolean;
var Detail: String;
begin
  Result := DesktopRuntimeReady;
  if not Result then
  begin
    Detail := '使用には .NET 10 デスクトップ ランタイム（Windows x64）が必要です。' + #13#10 +
      'https://dotnet.microsoft.com/ja-jp/download/dotnet/10.0';
    Log(Detail);
    SuppressibleMsgBox(Detail, mbError, MB_OK, IDOK);
  end;
end;
