# RdpManager

RdpManager は、複数の Windows PC へのリモートデスクトップ接続を一つの画面で管理する Windows アプリです。接続先をリストやサムネイルで探し、ダブルクリックで操作に移れます。接続を維持したまま別ウィンドウに移したり、すでに開いている Windows 標準のリモートデスクトップ接続（mstsc）を取り込んだりできます。

## 利用の準備

- **操作する PC** は Windows 11 x64 が対象です。標準セットアップには .NET 10 デスクトップ ランタイム（Windows x64）が必要です。[Microsoft の .NET 10 ダウンロード](https://dotnet.microsoft.com/ja-jp/download/dotnet/10.0)
- **RDP で接続される PC** は Windows Pro、Enterprise、Education、Windows Server などの RDP ホスト対応エディションが必要です。「設定」→「システム」→「リモート デスクトップ」で接続を許可します。[Windows の接続許可の設定](https://learn.microsoft.com/ja-jp/windows-server/remote/remote-desktop-services/remotepc/remote-desktop-allow-access)

- **サインイン中の画面を LAN で共有する場合** は、操作側・共有側ともに LAN 画面共有に対応した RdpManager を使います。共有側で「このPCを共有」を開き、初回に相手を確認して許可します。両方のアプリで確認済みの通信を維持している間はコードなしで再接続できます。無人承認は端末別で、既定はオフです。[LAN 画面共有の手順](docs/user-guide.md#サインイン中の-pc-を-lan-で共有する)

## インストール

1. KotorinToys 0.1.25 以降で「状態を更新」を押し、RdpManager を選んで「インストール」を押します。単体で導入する場合は、GitHub Releases で標準セットアップを選びます。ZIP や Full セットアップを用意した版では、そのリリースの添付一覧から選べます。[KotorinToys](https://github.com/KotorinChunChun/KotorinToys) · [RdpManager の公開版](https://github.com/KotorinChunChun/RdpManager/releases)
2. KotorinToys の一覧またはスタートメニューから RdpManager を起動します。

配布物の選び方、旧版からの移行、自動起動は利用ガイドを参照してください。[インストール・更新と自動起動](docs/user-guide.md#インストール更新と自動起動)

## 最初の RDP 接続

1. 管理画面左側の「追加」（＋）から「新規」を選び、PC 名または IP アドレスと利用アカウントを入力します。標準の RDP ポートは `3389` です。
2. 「保存」を押し、追加した接続先をダブルクリックして「リモート デスクトップ（RDP）」を選びます。Windows が資格情報を求めたら、接続先のアカウントでサインインします。
3. メインウィンドウに開いた接続画面をクリックして操作します。手元に戻るには、既定では Alt と Ctrl だけを一緒に押して離します。
4. あとで操作を続けるときは「非表示」を選びます。一覧から同じ接続先をダブルクリックすると画面に戻れます。接続を終えるときは「切断」を押し、確認画面で接続先名を確認して「切断」を選びます。

[利用ガイド — 画面の整理、公式 RDP の取込と分離、解像度、音声、バックアップ](docs/user-guide.md)

[開発者ガイド](https://github.com/KotorinChunChun/RdpManager/blob/main/docs/DEVELOPERS_GUIDE.md)

## ライセンス

RdpManager 独自のコードは [MIT ライセンス](LICENSE) です。KotorinToys 連携のコードには同梱の `KotorinToys-LICENSE` が適用されます。
