function DotNetInstallRoot: String;
begin
  if not RegQueryStringValue(HKLM64, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64', 'InstallLocation', Result) then
    Result := ExpandConstant('{commonpf64}\dotnet');
end;

function HasDotNet10Framework(const Root, Framework: String): Boolean;
var
  FrameworkDir: String;
  Entry: TFindRec;
begin
  Result := False;
  FrameworkDir := AddBackslash(Root) + 'shared\' + Framework;
  if not FindFirst(FrameworkDir + '\10.0.*', Entry) then Exit;
  try
    repeat
      if ((Entry.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0) and
         (StrToIntDef(Copy(Entry.Name, 6, Length(Entry.Name)), -1) >= 0) and
         FileExists(FrameworkDir + '\' + Entry.Name + '\' + Framework + '.deps.json') then
      begin
        Result := True;
        Exit;
      end;
    until not FindNext(Entry);
  finally
    FindClose(Entry);
  end;
end;

function DesktopRuntimeReady: Boolean;
var Root: String;
begin
  Root := DotNetInstallRoot;
  Result := FileExists(AddBackslash(Root) + 'dotnet.exe') and
    HasDotNet10Framework(Root, 'Microsoft.NETCore.App') and
    HasDotNet10Framework(Root, 'Microsoft.WindowsDesktop.App');
end;
