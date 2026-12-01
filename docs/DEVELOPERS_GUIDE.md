# 開発者ガイド

このページのコマンドはリポジトリのルートで実行します。

## 開発環境と起動

ソースから起動するには .NET 10 SDK をインストールし、PowerShell 7 で次を実行します。

```powershell
dotnet publish ./src/RdpManager/RdpManager.csproj -c Release -r win-x64 --self-contained false -o ./artifacts/release/v0.1.2
./artifacts/release/v0.1.2/RdpManager.exe
```

フレームワーク依存で発行した `RdpManager.exe` のランタイム検索先は、環境変数で明示した場所とシステムの .NET インストール先です。通常起動では管理画面を表示し、同じ配置のプロセスが稼働中ならその画面を表示します。`--startup` は無表示起動です。`--test` を指定すると設定の保存先と管理窓口が検証用に分かれ、データは `%LOCALAPPDATA%\RdpManager.Test\` を使います。

## KotorinToys の管理契約

- 永続 ID は `rdp-manager`、製品名は `RdpManager`、インストーラーの AppId は `KotorinToys.RdpManager` です。`tool.json` に製品バージョン、公開先、必須の .NET 10 デスクトップ ランタイム（Windows x64）を定義します。
- 管理契約2の `status`・`show`・`stop` は現在の Windows ユーザー専用の名前付きパイプで応答します。KotorinToys は応答 PID と実行ファイル・セッションを照合します。接続の開始中、管理接続の保持中、標準 RDP の取り込み中、モーダルダイアログの表示中は停止を拒否します。
- セットアップは現在のユーザーに登録し、`tool.json` と共通メンテナンスを同梱します。設定・接続履歴は `%LOCALAPPDATA%\RdpManager\` に保存します。自動起動の予約は KotorinToys の設定を使い、通常起動やインストールでは有効になりません。[標準管理製品の契約](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/definition-managed-products.md)

## 配布候補の生成

配布対象とする RdpManager および KotorinToys のコミットを確定し、それぞれの作業ツリーの差分を確認します。子のビルドスクリプトは、`-KotorinToysRoot` で指定したソースの共通メンテナンス、Inno テンプレート、配布入力のセキュリティ検査を使います。

```powershell
.\tools\Build-ManagedInstaller.ps1 -KotorinToysRoot '<KotorinToys のソースフォルダー>'
```

Inno Setup 7.1.0 のコンパイラーは固定 SHA-256 で確認されます。RdpManager と共通メンテナンスはフレームワーク依存で発行し、セットアップ開始前に x64 の `Microsoft.NETCore.App` と `Microsoft.WindowsDesktop.App` の 10.0 系を確認します。候補には本体、音声補助、`tool.json`、説明書、両方の MIT ライセンス表記が入ります。

成果物は `dev/history/vX.Y.Z/logs/<実行識別子>/` に生成されます。

- `RdpManager-X.Y.Z-setup.exe`
- `RdpManager-packages.json`
- `SHA256SUMS`

## 公開前後の確認

1. 配布入力の検査結果を確認します。セットアップ内の EXE の製品名・版・採用コミットと、同梱の `tool.json` を照合します。下書きに添付済みの候補もこの照合対象です。
2. 確認したコミットを `vX.Y.Z` タグの参照先にします。製品別台帳と `SHA256SUMS` をセットアップと一緒に添付し、公開後は GitHub の容量・digest と照合します。リリース本文に、必要なランタイム、未署名であること、Microsoft Edge 向けダウンロード手順を記載します。[配布の手順](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/distribution.md) · [リリースノートの共通テンプレート](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/release-notes-template.md)
3. KotorinToys で採用する子コミットと、公開側の `config/tools.json` の版・依存関係をそろえます。配布一覧の更新後、KotorinToys から公開版の取得、試験導入、無表示起動、再表示、正常停止、更新・削除を確認します。試験には別の導入先と架空データを使い、接続先・設定・履歴の保持を確認します。[公開情報一覧](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/public-release-cache.md)

## テスト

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
