#include "RdpManagerSetupRestart.iss"

var
  PreviousRunMode, PreviousRunDirectory: String;

function InvokeRdpManagerLifecycle(Operation, Directory, Extra: String; var Response: String): Boolean;
var
  Helper, ResultFile, Args: String;
  Lines: TArrayOfString;
  Code: Integer;
begin
  Result := False;
  Response := 'セットアップの実行状態を確認できません。';
  Helper := ExpandConstant('{tmp}\maintenance\RdpManager.SetupLifecycle.exe');
  ResultFile := ExpandConstant('{tmp}\rdpmanager-lifecycle.txt');
  if FileExists(ResultFile) and (not DeleteFile(ResultFile)) then Exit;
  Args := Operation + ' "{#ProductName}" ' + AddQuotes(RemoveBackslashUnlessRoot(Directory) + '/') +
          ' ' + AddQuotes(ResultFile) + Extra;
  if not Exec(Helper, Args, Directory, SW_HIDE, ewWaitUntilTerminated, Code) then
  begin
    Response := 'セットアップの終了・起動確認を開始できません。' + SysErrorMessage(Code);
    Exit;
  end;
  if LoadStringsFromFile(ResultFile, Lines) then
    if GetArrayLength(Lines) > 0 then
      Response := Lines[0];
  Result := Code = 0;
end;

function PrepareRdpManagerUpdate: String;
var Directory, Mode: String;
begin
  Result := '';
  Directory := ExpandConstant('{app}');
  if CompareText(PreviousRunDirectory, Directory) <> 0 then
  begin
    PreviousRunDirectory := Directory;
    PreviousRunMode := '';
  end;
  ExtractTemporaryFiles('{tmp}\maintenance\*');
  if not InvokeRdpManagerLifecycle('prepare', Directory, '', Mode) then
    Result := Mode
  else if (Mode = 'visible') or (Mode = 'hidden') then
    PreviousRunMode := Mode
  else if Mode <> 'stopped' then
    Result := '更新前の起動状態を確認できません。';
end;

<event('CurStepChanged')>
procedure RestoreRdpManagerAfterUpdate(CurStep: TSetupStep);
var MessageText, Directory: String;
begin
  if CurStep <> ssDone then Exit;
  Directory := ExpandConstant('{app}');
  if (PreviousRunMode = '') or (CompareText(PreviousRunDirectory, Directory) <> 0) or
     HasNoRestartApplicationsSwitch or (ExpandConstant('{param:KOTORINTOYS_MANAGED_UPDATE|}') = '1') then Exit;
  if not InvokeRdpManagerLifecycle('restart', Directory, ' "{#ProductVersion}" ' + PreviousRunMode, MessageText) then
  begin
    Log(MessageText);
    SuppressibleMsgBox('更新は完了しました。' + #13#10 + MessageText, mbInformation, MB_OK, IDOK);
  end;
end;
