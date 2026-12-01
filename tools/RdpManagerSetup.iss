#include SharedProductInstaller

[Code]
#include "DesktopRuntime.iss"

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
