function HasNoRestartApplicationsSwitch: Boolean;
var Index: Integer;
begin
  Result := False;
  for Index := 1 to ParamCount do
    if CompareText(ParamStr(Index), '/NORESTARTAPPLICATIONS') = 0 then
    begin
      Result := True;
      Exit;
    end;
end;
