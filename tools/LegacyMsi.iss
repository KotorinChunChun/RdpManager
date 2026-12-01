function IsLegacyMsi(Root: Integer): Boolean;
var Key, Name, Version: String; WindowsInstaller: Cardinal;
begin
  Key := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{50578013-244A-0E70-4369-876BDE48FD17}';
  Result := RegQueryStringValue(Root, Key, 'DisplayName', Name) and
    (CompareText(Name, 'RdpManager') = 0) and
    RegQueryStringValue(Root, Key, 'DisplayVersion', Version) and
    (Version = '0.1.0') and
    RegQueryDWordValue(Root, Key, 'WindowsInstaller', WindowsInstaller) and
    (WindowsInstaller = 1);
end;

function LegacyMsiMigrationNotice: String;
begin
  Result := '';
  if IsLegacyMsi(HKCU) or IsLegacyMsi(HKLM64) or IsLegacyMsi(HKLM32) then
    Result := '旧 MSI 版 RdpManager 0.1.0 があるため導入を中止しました。' + #13#10 +
      'Windows の「設定」→「アプリ」→「インストールされているアプリ」で旧版をアンインストールし、再度セットアップを実行してください。' + #13#10 +
      '接続先・設定・履歴が入っている %LOCALAPPDATA%\RdpManager は残してください。';
end;
