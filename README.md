# RdpManager

RdpManager は、複数の Windows PC へのリモートデスクトップ接続を一つの画面で管理する Windows アプリです。接続先をリストやサムネイルで探し、ダブルクリックで操作に移れます。接続を維持したまま別ウィンドウに移したり、すでに開いている Windows 標準のリモートデスクトップ接続（mstsc）を取り込んだりできます。

## 利用の準備

- **操作する PC** は Windows 11 x64 が対象です。セットアップの前に .NET 10 デスクトップ ランタイム（Windows x64）をインストールしてください。[Microsoft の .NET 10 ダウンロード](https://dotnet.microsoft.com/ja-jp/download/dotnet/10.0)
- **接続先の PC** は Windows Pro、Enterprise、Education、Windows Server などの RDP ホスト対応エディションが必要です。「設定」→「システム」→「リモート デスクトップ」で接続を許可します。[Windows の接続許可の設定](https://learn.microsoft.com/ja-jp/windows-server/remote/remote-desktop-services/remotepc/remote-desktop-allow-access)

## インストール

1. [KotorinToys](https://github.com/KotorinChunChun/KotorinToys) 0.1.25 以降で一覧を更新し、RdpManager を選んでインストールします。単体では [GitHub Releases](https://github.com/KotorinChunChun/RdpManager/releases) の `RdpManager-0.1.2-setup.exe` を使用します。
2. KotorinToys の一覧またはスタートメニューから RdpManager を起動します。接続先で使う音声補助プログラムは、インストール先の `RdpManager.RemoteAudio.exe` です。

ランタイム同梱版から切り替える場合は、.NET 10 デスクトップ ランタイムを用意してから旧版をアンインストールし、セットアップを実行すると旧版のランタイムファイルも整理できます。接続先とユーザー設定は保持されます。

旧版の MSI を導入済みの場合は、RdpManager を終了し、Windows の「インストールされているアプリ」で旧版をアンインストールしてからセットアップを実行します。接続先とユーザー設定は同じ場所に保持されます。

## 最初の接続

1. 管理画面左側の「追加」（＋）から「新規」を選び、PC 名または IP アドレスと利用アカウントを入力します。標準の RDP ポートは `3389` です。
2. 「保存」を押し、追加した接続先をダブルクリックします。Windows が資格情報を求めたら、接続先のアカウントでサインインします。
3. メインウィンドウに開いた接続画面をクリックして操作します。手元に戻るには、既定では Alt と Ctrl だけを一緒に押して離します。
4. あとで操作を続けるときは「非表示」を選びます。一覧から同じ接続先をダブルクリックすると画面に戻れます。接続を終えるときは「切断」を押し、確認画面で接続先名を確認して「切断」を選びます。

[利用ガイド — 画面の整理、公式 RDP の取込と分離、解像度、音声、バックアップ](docs/user-guide.md)

[開発者ガイド](https://github.com/KotorinChunChun/RdpManager/blob/main/docs/DEVELOPERS_GUIDE.md)

## ライセンス

RdpManager 独自のコードは [MIT ライセンス](LICENSE) です。KotorinToys 連携のコードには同梱の `KotorinToys-LICENSE` が適用されます。
