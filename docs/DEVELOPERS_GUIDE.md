# 開発者ガイド

このページのコマンドはリポジトリのルートで実行します。

ソースから起動するには .NET 10 SDK をインストールし、PowerShell 7 で次を実行します。

```powershell
dotnet publish ./src/RdpManager/RdpManager.csproj -c Release -r win-x64 --self-contained false -o ./artifacts/release/v0.1.2
./artifacts/release/v0.1.2/RdpManager.exe
```

配布用 EXE は、明示された .NET の場所またはシステムにインストールされた .NET を参照します。旧版から残った同じフォルダー内のランタイムは参照しません。

標準セットアップは、共通メンテナンス・配布テンプレートを持つ KotorinToys の採用ソースと Inno Setup から生成します。
本体と共通メンテナンスはフレームワーク依存で発行します。セットアップと起動には、事前に導入した .NET 10 デスクトップ ランタイム（Windows x64）を使います。

```powershell
.\tools\Build-ManagedInstaller.ps1 -KotorinToysRoot '<KotorinToys のソースフォルダー>'
```

画面と RDP クライアントの実装は `src/RdpManager`、接続先データと取込処理は `src/RdpManager.Core`、接続先で動く音声補助プログラムは `src/RdpManager.RemoteAudio` にあります。

次のテストは Windows 上で実行します。画面操作を含むテストには対話デスクトップが必要です。最後のコマンドは同じ PC 上の一時 TCP ポートで接続終了・再試行・ウィンドウ移動を検証します。

```powershell
dotnet run --project tests/RdpManager.Core.Tests -c Release
dotnet run --project tests/RdpManager.Windows.Tests -c Release
dotnet run --project tests/RdpManager.Rdp.Tests -c Release
dotnet run --project tests/RdpManager.App.Tests -c Release
dotnet run --project tests/RdpManager.App.Tests -c Release -- --loopback
```

実際の標準 RDP からの取込を試験する場合は、接続を中断してよい検証機と、Windows に資格情報を保存した検証用アカウントを指定します。標準 RDP の接続確認が表示されたら対象を確認して応答してください。試験は再生と録音を無効にし、一時的な接続先一覧を使って登録・再接続・接続情報の表示・削除を確認します。

```powershell
dotnet run --project tests/RdpManager.App.Tests -c Release -- --live-import 'test-pc' 'rdp-qa'
```

自動解像度を実機で確認するには、同じ条件の検証機を次のコマンドに指定します。試験中にウィンドウを拡大・縮小し、接続先の応答と原寸表示を照合します。

```powershell
dotnet run --project tests/RdpManager.App.Tests -c Release -- --live-resolution 'test-pc' 'rdp-qa'
```

ファイル転送の両方向、同名ファイル、ポリシーによる拒否をローカルのテストファイルで確認するには、同じ版の補助プログラムをビルドしてから転送テストに指定します。

```powershell
.\tools\Build-RemoteAudio.ps1
dotnet run --project tests/RdpManager.App.Tests -c Release -- --file-protocol .\artifacts\release\v0.1.2\RdpManager.RemoteAudio.exe
```
