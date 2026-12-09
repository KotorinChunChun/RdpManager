# 開発者ガイド

このページのコマンドはリポジトリのルートで実行します。

## 開発環境と起動

ソースから起動するには .NET 10 SDK をインストールし、PowerShell 7 で次を実行します。

```powershell
dotnet publish ./src/RdpManager/RdpManager.csproj -c Release -r win-x64 --self-contained false -o ./artifacts/release/v0.1.4
./artifacts/release/v0.1.4/RdpManager.exe
```

フレームワーク依存で発行した `RdpManager.exe` と同梱メンテナンスは、Windows に導入された x64 の共有 .NET ランタイムを参照します。標準セットアップと Full も同じ導入先を確認します。通常起動では管理画面を表示し、同じ配置のプロセスが稼働中ならその画面を表示します。`--startup` は無表示起動です。`--test` を指定すると設定の保存先と管理窓口が検証用に分かれ、データは `%LOCALAPPDATA%\RdpManager.Test\` を使います。

アプリ内2画面モードをソースから試す場合は、Rust（Windows MSVC x64）と Visual C++ ビルドツールを用意し、発行した本体と同じフォルダーへ補助プログラムを生成します。

```powershell
.\tools\Build-DualMonitor.ps1 -OutputDirectory .\artifacts\release\v0.1.4
```

## KotorinToys の管理契約

- 永続 ID は `rdp-manager`、製品名は `RdpManager`、インストーラーの AppId は `KotorinToys.RdpManager` です。`tool.json` に製品バージョン、公開先、必須の .NET 10 デスクトップ ランタイム（Windows x64）を定義します。
- 管理契約2の `status`・`show`・`stop` は現在の Windows ユーザー専用の名前付きパイプで応答します。`status` の版表記は初回版では3成分、訂正版では第4成分まで返します。KotorinToys は応答 PID と実行ファイル・セッションを照合します。接続の開始中、管理接続の保持中、標準 RDP の取り込み中、モーダルダイアログの表示中は停止を拒否します。
- セットアップは現在のユーザーに登録し、`tool.json` と共通メンテナンスを同梱します。設定・接続履歴は `%LOCALAPPDATA%\RdpManager\` に保存します。自動起動の予約は KotorinToys の設定を使い、通常起動やインストールでは有効になりません。[標準管理製品の契約](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/definition-managed-products.md)

## 配布候補の生成

配布対象とする RdpManager および KotorinToys のコミットを確定し、それぞれの作業ツリーの差分を確認します。子のビルドスクリプトは、`-KotorinToysRoot` で指定したソースの共通メンテナンス、Inno テンプレート、配布入力のセキュリティ検査を使います。

```powershell
.\tools\Build-ManagedInstaller.ps1 -KotorinToysRoot '<KotorinToys のソースフォルダー>' -Channel Development
```

`-Channel` は必須です。アプリの自己アップデートが追う GitHub Releases の区分を決めます。`Stable`（通常版）は通常リリースを、`Development`（開発版）はプレリリースだけを更新先にします。値は EXE のアセンブリメタデータ `ReleaseChannel` に入ります。生成した区分と GitHub での公開区分（`Stable` は通常リリース、`Development` は Pre-release）は必ずそろえます。取り違えると、利用者は本来の区分の更新を受け取れません。`-Channel` を付けずにビルドしたものと ZIP 版は、自己アップデートしません。

自己アップデートは、このリポジトリの Release に添付された `RdpManager-X.Y.Z-setup.exe`・`RdpManager-packages.json`・`SHA256SUMS` がそろった版だけを対象にします。ダウンロードしたセットアップの SHA-256 を、`SHA256SUMS` と配布台帳の両方と照合します。セットアップは `/SILENT /SUPPRESSMSGBOXES /NORESTART` で起動し、終了と再起動は既存の更新手順（`prepare`／`restart`）に任せます。

訂正版は初回の訂正で `vX.Y.Z.1`、以降は第4成分を1つ増やします。第4成分には 1～65535 を使い、製品定義、プロジェクト、タグ、配布台帳、ファイル名、製品表示、管理IPCを揃えます。旧Releaseの本文・区分・資産を控えて取り下げ、Gitタグを保持します。KotorinToysの取り下げ台帳と公開索引を確認してから、同じ区分で訂正版を公開します。KotorinToys 0.1.26 以降の配布スクリプトと共通メンテナンスを使います。[訂正公開の手順](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/corrected-releases.md)

Inno Setup 7.1.0 のコンパイラーは固定 SHA-256 で確認されます。RdpManager と共通メンテナンスはフレームワーク依存で発行し、標準セットアップは開始前に x64 の `Microsoft.NETCore.App` と `Microsoft.WindowsDesktop.App` の 10.0 系を確認します。候補には本体、音声補助、2画面接続の補助プログラム、`tool.json`、説明書、各ライセンス表記が入ります。

通常は標準セットアップを生成します。ZIP 版が必要な場合は `-Portable` を指定します。ランタイム同梱版の依頼があった場合は `-Full` を指定します。Full は Microsoft 公式の Desktop Runtime x64 インストーラーを同梱し、生成時に公式メタデータの SHA-512 と Microsoft の Authenticode 署名を照合します。実行時は同梱ファイルの SHA-256 を確認し、必要な場合に共有ランタイムを導入します。続く標準セットアップは元のユーザーで実行します。

成果物は `dev/history/vX.Y.Z/logs/<実行識別子>/` に生成されます。

- `RdpManager-X.Y.Z-setup.exe` — KotorinToys 対応の標準セットアップ
- `RdpManager-X.Y.Z-win-x64.zip` — `-Portable` を指定した場合の ZIP 版
- `RdpManager-X.Y.Z-setup-full.exe` — `-Full` を指定した場合の Desktop Runtime インストーラー同梱版
- `RdpManager-packages.json` — 標準セットアップ1件の配布台帳
- `SHA256SUMS` — 生成した配布物の照合用

## 既存導入の更新

標準セットアップは登録済みの導入先を照合し、共通メンテナンスを通じて現在のユーザー・セッションにある対象PIDに正常終了を要求します。IPCが拒否した場合は返された理由を表示します。終了を受理しても、対象プロセスが実際に終了するまでは置き換えを進めません。旧版が保存や終了確認で処理を続けた場合は、終了を確認できなかった旨をログと準備画面へ出します。

単体起動のセットアップは、実行中だったアプリを更新成功後に一度だけ起動し、画面表示・無表示の状態を復元します。停止中だった場合や更新に失敗した場合はセットアップから起動しません。管理側が再起動を担当する場合は、標準版とFull版は、管理側が渡す /NORESTARTAPPLICATIONS と従来の /KOTORINTOYS_MANAGED_UPDATE=1 の両方に対応します。Full版はこれらの指定を標準セットアップへ引き継ぎます。この指定でも対象照合と正常終了は実行します。既存のKotorinToysが先に停止した場合も、単体セットアップからは起動しません。

旧版の管理IPCを使う隔離試験は、Inno Setup 7.1.0 と .NET 10 SDK がある Windows で tests/Run-SetupLifecycle.ps1 に -KotorinToysRoot と -InnoCompiler を指定して実行します。試験用の製品ID・導入先・保存データを使用します。

## 公開前後の確認

1. 配布入力の検査結果を確認します。セットアップ内の EXE の製品名・版・採用コミットと、同梱の `tool.json` を照合します。下書きに添付済みの候補もこの照合対象です。
2. 確認したコミットを `vX.Y.Z` タグの参照先にします。製品別台帳と `SHA256SUMS` をセットアップと一緒に添付し、公開後は GitHub の容量・digest と照合します。リリース本文に、必要なランタイム、未署名であること、Microsoft Edge 向けダウンロード手順を記載します。[配布の手順](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/distribution.md) · [リリースノートの共通テンプレート](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/release-notes-template.md)
3. KotorinToys で採用する子コミットと、公開側の `config/tools.json` の版・依存関係をそろえます。配布一覧の更新後、KotorinToys から公開版の取得、試験導入、無表示起動、再表示、正常停止、更新・削除を確認します。試験には別の導入先と架空データを使い、接続先・設定・履歴の保持を確認します。[公開情報一覧](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/public-release-cache.md)

## テスト

画面と RDP クライアントの実装は `src/RdpManager`、接続先データと取込処理は `src/RdpManager.Core`、接続先で動く音声補助プログラムは `src/RdpManager.RemoteAudio` にあります。

### 普段の修正を確認する

画面操作を含むテストは Windows の対話デスクトップで実行します。アプリのテストをビルドしたら項目を選び、同じビルドで繰り返すときは `--no-build` を使います。

```powershell
dotnet build tests/RdpManager.App.Tests -c Release
dotnet run --project tests/RdpManager.App.Tests -c Release --no-build -- --list-checks
dotnet run --project tests/RdpManager.App.Tests -c Release --no-build -- --check storage-settings workspace
```

| 変更箇所 | 選ぶ項目の例 |
| --- | --- |
| 保存先・保存結果の設定画面 | `storage-settings` |
| タブ・ウィンドウ配置の保存と復元 | `workspace` |
| 接続ツールバーの表示 | `session-toolbar`。原寸表示や描画領域に影響する場合は `session-layout` も実行 |
| 自動解像度・複数画面の設定 | `automatic-resolution` または `monitor-layout` |
| 通信断や終了処理 | `reconnect` または `application-exit` |

複数の項目は空白で区切ります。CLIに表示される `RUN` が実行対象です。`--layout` は複数の画面レイアウトをまとめて確認するときに使います。接続方式・通信・入力に変更がある場合は、該当する接続試験も実行します。

### 広範な変更やリリース前の検証

引数を付けないアプリテストは全項目を実行します。最後のコマンドは同じ PC 上の一時 TCP ポートで接続終了・再試行・ウィンドウ移動を検証します。

```powershell
dotnet run --project tests/RdpManager.Core.Tests -c Release
dotnet run --project tests/RdpManager.Windows.Tests -c Release
dotnet run --project tests/RdpManager.Rdp.Tests -c Release
dotnet run --project tests/RdpManager.App.Tests -c Release
dotnet run --project tests/RdpManager.App.Tests -c Release -- --loopback
```

### WebRTCとアプリ内2画面の回帰試験

.NET 10 SDK、WebView2ランタイム、Rust（Windows MSVC x64）、Visual C++ ビルドツールを使います。x64のC++ビルド環境が有効なPowerShellから実行してください。試験用のウィンドウは自動で開閉します。クリックやパスワード入力は不要です。

```powershell
pwsh -NoProfile -File .\tests\Run-ScreenRegression.ps1
```

片方だけを変更した場合は `-Suite WebRTC` または `-Suite DualMonitor` を付けます。WebRTCだけを実行すると、RustとVisual C++のビルドはスキップされます。

WebRTCはファイルとHTTPから開いた受信ページで、映像、許可した入力、許可の取り消し、共有停止を検証します。2画面表示は同じPC上の模擬RDPサーバーに接続し、認証、左右の映像と入力座標、切り替え中の接続維持、切断を検証します。各試験の結果は `results.json` に記録され、ログ保存先がCLIに表示されます。両試験の共通ビルドに失敗した場合は `SKIP` を記録します。失敗または未実行の試験がある場合、終了コードは1です。

依存関係の取得と.NETの復元が済んだ環境では `-Offline` を指定できます。PATH上と別の.NET 10 SDKを使うには `-DotNetPath` にその `dotnet.exe` を指定します。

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
dotnet run --project tests/RdpManager.App.Tests -c Release -- --file-protocol .\artifacts\release\v0.1.3\RdpManager.RemoteAudio.exe
```
