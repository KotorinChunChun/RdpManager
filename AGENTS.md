# RdpManager 開発規約

- PowerShell は pwsh を使う。文書とコミットは日本語で記録する。
- README は利用者向けとし、現行の使い方や再現可能な開発手順は docs に置く。
- 版別の要求は `dev/history/vX.Y.Z/vX.Y.Z-req.md`、実装計画・報告は `vX.Y.Z-imp.md`、必要な進捗管理は `vX.Y.Z-task.md` に置く。工程の完了による移動は行わない。
- テスト動画・生ログ・検査結果は `dev/history/vX.Y.Z/logs/<実行識別子>/` に置く。版別報告には検証結果の要約を残す。
- 開発用の秘密情報は `C:\AI\env\RdpManager\` に保存する。実機の接続先、アカウント名、接続設定や資格情報、ログ・録画は Git や配布物に含めない。テストには架空データを使う。
- 動作を変更したフェーズごとに影響範囲を検証してコミットする。公開前に配布物とコミットの範囲を確認し、機密情報を点検する。
- 普段の修正は、変更箇所と影響を受ける操作だけをCLIで検証する。アプリのテストは `--list-checks` で候補を確認し、`--check` で必要な項目をまとめて実行する。共通処理を変更した場合は影響範囲に合わせて広げ、全体試験は広範な修正やリリース前に行う。
- 文書の配置と記載範囲は [KotorinToys の文書の編集方針](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/documentation-policy.md) に従う。文書のみの変更ではリンク・見出し・差分を確認する。
- KotorinToys 連携には [標準管理製品の契約](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/definition-managed-products.md) と [共通起動規約](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/startup-settings.md) を適用する。新しい独自ウィンドウのタイトルは `WindowTitle.Create` を使う。操作説明はツールチップやアクセシビリティ名に置く。
- 配布時は [配布の手順](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/distribution.md) と [リリースノートの共通テンプレート](https://github.com/KotorinChunChun/KotorinToys/blob/main/docs/development/release-notes-template.md) に従う。未署名のセットアップはその旨と Microsoft Edge 向け手順をリリース本文に記載する。
- 実機試験では、試験で開いた先行 RDP 接続を通常切断してから同じ PC に接続し直す。既存の接続状態と登録データを保持し、試験終了時は試験で開いた接続と通知が残っていないことを確認する。
